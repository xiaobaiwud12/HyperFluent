import argparse
import hashlib
import io
import json
import os
import re
from pathlib import Path
import secrets
import shutil
import subprocess
import time

HERE = Path(__file__).resolve().parent
DEFAULT_ACCEL = "whpx" if os.name == "nt" else "kvm"
DEVICE_VFS = ("device-vfs", "device-vfs-cli", "device-vfs-external", "device-vfs-restart")
CANDIDATE_CONTROLS = ("reentry", "device-vfs-cli", "device-vfs-external")


def configure_guest(settings):
    settings.build = "19044" if settings.os == "10" else "26100"
    settings.role = {"takeover": "oem", "takeover-upgrade": "oem", "coexist": "oem",
                     "oem-netfilter": "oem", "oem-tm2424": "oem", "device": "device",
                     **dict.fromkeys(DEVICE_VFS, "device")}.get(settings.scenario, "standard")
    oem = settings.role != "standard"
    settings.base_key = f"{settings.os}-{settings.role}" if oem else settings.os
    # The device service needs the separator. Each boot task accepts exactly one ID.
    settings.serial = "HyperFluent/Disposable" if settings.role == "device" else "HyperFluentDisposable"
    settings.vendor, settings.board = ("Xiaomi", "TM2420") if oem else ("QEMU", "HF-Board")
    settings.ready = f"HF BASE READY {settings.build} {settings.role} {settings.board}"
    cpu = settings.cpu or ("max" if settings.accel == "tcg" else
                           "host,cet-ss=off" if settings.os == "10" and settings.accel == "whpx" else "host")
    settings.hardware = [
        "-machine", "q35", "-accel", settings.accel, "-cpu", cpu, "-m", "6144", "-smp", "4", "-vga", "std",
        "-nic", "user,model=e1000,restrict=on" if oem else "none",
        "-smbios", f"type=1,manufacturer={settings.vendor},product=HF-LAB,serial={settings.serial}",
        "-smbios", f"type=2,manufacturer={settings.vendor},product={settings.board},serial=DisposableBoard",
    ]


def guest_script(name, settings):
    script = (HERE / name).read_text(encoding="utf-8")
    return (script.replace("__LAB_SERIAL__", settings.serial)
            .replace("__LAB_BUILD__", settings.build)
            .replace("__LAB_VENDOR__", settings.vendor)
            .replace("__LAB_BOARD__", settings.board)
            .replace("__LAB_ROLE__", settings.role).encode("utf-8-sig"))


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def source_commit():
    value = os.environ.get("HF_SOURCE_COMMIT")
    if value:
        return value
    return subprocess.check_output(
        ["git", "rev-parse", "HEAD"], cwd=HERE.parents[1], text=True
    ).strip()


def package_assets(packages, version):
    assets = []
    for extension in ("msi", "zip"):
        path = packages / f"HyperFluent-{version}-win-x64.{extension}"
        assets.append({"name": path.name, "size": path.stat().st_size, "sha256": sha256(path)})
    return assets


def candidate_source(packages, version):
    commit = os.environ.get("HF_SOURCE_COMMIT", "")
    run = os.environ.get("HF_SOURCE_RUN_ID", "")
    attempt = os.environ.get("HF_SOURCE_ATTEMPT", "")
    tag = os.environ.get("HF_RELEASE_TAG", "")
    if (os.environ.get("HF_LAB_PHASE") != "candidate" or not re.fullmatch(r"[0-9a-f]{40}", commit)
            or not re.fullmatch(r"[1-9][0-9]*", run) or not re.fullmatch(r"[1-9][0-9]*", attempt)
            or not re.fullmatch(rf"v{re.escape(version)}-rc\.[1-9][0-9]*", tag)
            or subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=HERE, text=True).strip() != commit):
        raise ValueError("Missing or inconsistent candidate identity")
    manifest = json.loads((packages / "release-manifest.json").read_text(encoding="utf-8-sig"))
    if (manifest["schema"] != 2 or manifest["version"] != version or manifest["sourceCommit"] != commit
            or manifest["sourceRunId"] != run or manifest["sourceAttempt"] != attempt
            or sorted(manifest["assets"], key=lambda asset: asset["name"]) != package_assets(packages, version)):
        raise ValueError("Candidate source or assets differ from CI manifest")
    return f"candidate {tag} commit={commit} run={run} attempt={attempt}", manifest["assets"]


def write_receipt(target, settings, build, packages, guest_output, startup_recovery=False, expected_assets=None):
    assets = package_assets(packages, settings.version)
    if expected_assets is not None and assets != sorted(expected_assets, key=lambda asset: asset["name"]):
        raise RuntimeError("Candidate assets changed during the run")
    receipt = {
        "schema": 2,
        "completedAt": int(time.time()),
        "status": "passed",
        "phase": os.environ.get("HF_LAB_PHASE"),
        "tag": os.environ.get("HF_RELEASE_TAG"),
        "scenario": settings.scenario,
        "version": settings.version,
        "sourceCommit": source_commit(),
        "sourceRunId": os.environ.get("HF_SOURCE_RUN_ID"),
        "sourceAttempt": os.environ.get("HF_SOURCE_ATTEMPT"),
        "os": {"requested": settings.os, "build": build},
        "guest": {"name": settings.name, "baseKey": settings.base_key, "receipt": guest_output.splitlines()[-1]},
        "runtime": settings.runtime,
        "previous": sha256(Path(settings.previous)) if settings.previous else None,
        "assets": assets,
    }
    if startup_recovery:
        receipt["startupRecovery"] = True
    (target / "acceptance-receipt.json").write_text(
        json.dumps(receipt, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
    )


def disc(output, label, files):
    import pycdlib

    image = pycdlib.PyCdlib()
    image.new(interchange_level=3, joliet=3, vol_ident=label)
    for index, (name, content) in enumerate(files.items()):
        entry = dict(iso_path=f"/DATA{index:04}.BIN;1", joliet_path="/" + name)
        if isinstance(content, bytes):
            image.add_fp(io.BytesIO(content), len(content), **entry)
        else:
            image.add_file(str(content), **entry)
    image.write(str(output))
    image.close()


def prepare(settings, target):
    if not settings.accept_evaluation_terms:
        raise ValueError("Read and accept the Microsoft evaluation terms before provisioning")
    source = Path(f"win{settings.os}.iso").resolve(strict=True)
    password = secrets.token_hex(20) + "!Aa9"
    answer = (HERE / "Unattend.xml").read_text(encoding="utf-8").replace("__LOCAL_PASSWORD__", password)
    disc(target / "setup.iso", "HFSETUP", {
        "Autounattend.xml": answer.encode(),
        "Init.ps1": guest_script("Init.ps1", settings),
        "Boot.ps1": guest_script("Boot.ps1", settings),
    })
    subprocess.run([settings.img, "create", "-f", "qcow2", str(target / "disk.qcow2"), "80G"], check=True)
    shutil.copyfile("vars.fd", target / "vars.fd")
    return [source, target / "setup.iso"]


def qemu_command(settings, discs):
    command = [settings.exe, "-L", str(settings.share), *settings.hardware,
               "-display", "none", "-qmp", "stdio", "-monitor", "none", "-serial", "file:serial.log",
               "-drive", f"if=pflash,format=raw,unit=0,readonly=on,file={settings.share / 'edk2-x86_64-code.fd'}",
               "-drive", "if=pflash,format=raw,unit=1,file=vars.fd",
               "-drive", "file=disk.qcow2,format=qcow2,if=ide,index=0"]
    for index, path in enumerate(discs, start=1):
        command.extend(["-drive", f"file={path},format=raw,readonly=on,media=cdrom,if=ide,index={index}"])
    if settings.action == "prepare":
        command.extend(["-boot", "order=c,once=d"])
    else:
        # Keep the second optical drive from setup, with its installation media ejected.
        command.extend(["-drive", "if=ide,index=2,media=cdrom,readonly=on"])
    return command


def launch(settings, target, discs):
    command = qemu_command(settings, discs)
    with (target / "qemu.log").open("wb") as errors, (target / "events.log").open("wb") as events:
        with subprocess.Popen(command, cwd=target, stdin=subprocess.PIPE, stdout=events, bufsize=0,
                              stderr=errors, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)) as process:
            def send(action, **arguments):
                process.stdin.write(json.dumps(dict(execute=action, arguments=arguments)).encode() + b"\n")
                process.stdin.flush()

            try:
                send("qmp_capabilities")
                start = time.monotonic()
                next_snapshot = 15
                messages = ""
                while process.poll() is None:
                    elapsed = time.monotonic() - start
                    if elapsed > settings.timeout:
                        raise TimeoutError(f"Guest timeout after {settings.timeout}s")
                    if (target / "stop").exists():
                        raise InterruptedError("Requested stop")
                    if (target / "serial.log").exists():
                        current = (target / "serial.log").read_text(encoding="ascii", errors="replace")
                        for line in current[len(messages):].splitlines():
                            if line.startswith("HF "):
                                print(line, flush=True)
                        messages = current
                        if "HF FAIL" in current:
                            send("screendump", filename="failure.png", format="png")
                            time.sleep(1)
                            raise RuntimeError("Guest rejected the run")
                    if settings.action == "prepare" and 2 < elapsed < 12:
                        send("send-key", keys=[dict(type="qcode", data="spc")])
                    if elapsed >= next_snapshot and not any(
                        marker in messages for marker in ("HF PASS ", "HF DIAGNOSTIC PASS ", "HF BASE READY ")
                    ):
                        send("screendump", filename="screen.png", format="png")
                        next_snapshot = elapsed + 15
                    time.sleep(0.7)
                if process.returncode:
                    raise RuntimeError(f"QEMU exited {process.returncode}: see {target / 'qemu.log'}")
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait()
    events = [json.loads(line) for line in (target / "events.log").read_text().splitlines()]
    messages = (target / "serial.log").read_text(encoding="ascii", errors="replace")
    check_shutdown(events, messages, settings.action)
    return messages


def check_shutdown(events, messages, action):
    shutdowns = [e["data"]["reason"] for e in events if e.get("event") == "SHUTDOWN"]
    if shutdowns != ["guest-shutdown"]:
        raise RuntimeError("Expected one normal guest shutdown")
    if action == "run":
        lines = messages.splitlines()
        requested = sum(line.startswith(("HF reboot requested", "HF pending removal, reboot requested",
                                         "HF reboot before ")) for line in lines)
        resets = [e["data"]["reason"] for e in events if e.get("event") == "RESET"]
        if resets != ["guest-reset"] * requested or sum(s.startswith("HF BOOT ") for s in lines) != requested + 1:
            raise RuntimeError("Unexpected guest restart or incomplete boot")
        for line in lines:
            if line.startswith("HF evaluation until ") and time.time() >= int(line.split()[-1]):
                raise RuntimeError("Guest evaluation window ended during the test")


def base_markers(messages):
    return [line for line in messages.splitlines() if line.startswith("HF BASE READY ")]


def base_record(settings):
    return {"build": settings.build, "baseKey": settings.base_key, "hardware": settings.hardware}


def evaluation_window(base, settings):
    # An overlay never starts a new evaluation. Use the original installation's QMP timeline.
    path = base.parent / "evaluations" / (base.name + ".json")
    if not path.exists():
        return None
    evidence = json.loads(path.read_text(encoding="utf-8-sig"))
    end = evidence["until"]
    source = (base.parent / evidence["source"]).resolve(strict=True)
    if (evidence["approved"] is not True or evidence["base"] != base.name
            or evidence["baseKey"] != settings.base_key or evidence["build"] != settings.build
            or source.parent != base.parent or type(end) is not int):
        raise ValueError("Invalid or unapproved lab evaluation")
    events = [json.loads(line) for line in (source / "events.log").read_text().splitlines()]
    check_shutdown(events, "", "prepare")
    start = next(e["timestamp"]["seconds"] for e in events if "timestamp" in e)
    ready = next(e["timestamp"]["seconds"] for e in events if e.get("event") == "SHUTDOWN")
    installed = evidence["installDate"]
    if (type(installed) is not int or not start < installed <= ready <= time.time() < end
            or end > installed + 90 * 86400):
        raise ValueError("Invalid or expired evaluation period")
    return {"start": start, "ready": ready, "installDate": installed, "until": end}


def check_base(settings):
    base = Path(settings.base).resolve(strict=True)
    messages = (base / "serial.log").read_text(encoding="ascii", errors="replace")
    markers = base_markers(messages)
    record = (base / "ready").read_text(encoding="ascii")
    # The old device marker came from an HF-Board guest. Only ordinary bases kept their profile.
    legacy = (settings.role == "standard" and settings.accel == DEFAULT_ACCEL and settings.cpu is None
              and record == settings.build and markers == [f"HF BASE READY {settings.build}"])
    if not legacy and (markers != [settings.ready] or json.loads(record) != base_record(settings)):
        raise ValueError(f"Incorrect base guest {base.name}: expected {settings.ready}")
    for path in (base / "disk.qcow2", base / "vars.fd"):
        if not path.is_file() or path.stat().st_size == 0:
            raise ValueError(f"Missing or empty base file: {path}")
    settings.evaluation = evaluation_window(base, settings)
    return base


def run_overlay(settings, target, base, files):
    disc(target / "test.iso", "HFTEST", files)
    subprocess.run([settings.img, "create", "-f", "qcow2", "-F", "qcow2", "-b",
                    str(base / "disk.qcow2"), str(target / "disk.qcow2")], check=True)
    shutil.copyfile(base / "vars.fd", target / "vars.fd")
    return launch(settings, target, [target / "test.iso"])


def run_oem_control(settings, target, base):
    if (not target.name.startswith("diag-") or settings.base_key != "11-oem" or settings.tier != "primary"
            or not settings.installer or not settings.accept_xiaomi_terms or settings.packages or settings.version
            or settings.startup_recovery or settings.previous or settings.fixture or settings.old_builds
            or settings.redist or settings.webview):
        raise ValueError("OEM control requires diag-, Win11 OEM, primary installer and accepted terms only")
    script = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=HERE, text=True).strip()
    if settings.scenario == "oem-tm2424":
        # check_base already validated the original OEM hardware. Only the disposable
        # overlay and its Guest.ps1 receive the alternate board, never the ready record.
        settings.board = "TM2424"
        index = settings.hardware.index("type=2,manufacturer=Xiaomi,product=TM2420,serial=DisposableBoard")
        settings.hardware[index] = "type=2,manufacturer=Xiaomi,product=TM2424,serial=DisposableBoard"
    files = {name: guest_script(name, settings) for name in
             ("Guest.ps1", "Ui.ps1", "Inventory.ps1", "Runtime.ps1", "OemNetFilter.ps1")}
    if getattr(settings, "vfs_probe", False):
        files["OemVfs.cs"] = (HERE / "OemVfs.cs").read_bytes()
    files.update({"Scenario.txt": settings.scenario.encode("ascii"), "Version.txt": b"6.0.2.47", "Runtime.txt": b"6.0.2.47",
                  "Source.txt": f"diagnostic scripts={script} OEM only".encode("ascii"),
                  "Xiaomi.exe": Path(settings.installer)})
    if settings.evaluation:
        files["Evaluation.json"] = json.dumps(settings.evaluation).encode("ascii")
    messages = run_overlay(settings, target, base, files)
    check_result(messages, settings.scenario, "6.0.2.47", settings.build, True, False)
    if getattr(settings, "vfs_probe", False):
        check_vfs(messages)
    if settings.discard:
        (target / "test.iso").unlink()
        (target / "disk.qcow2").unlink()


def control_evidence(messages, prefixes, expected, candidate, label):
    if candidate:
        boot = ["HF BOOT 26100", f"HF {candidate}"]
        ordered = boot.copy()
        for step in expected:
            ordered.append(step)
            if isinstance(step, str) and step.startswith("HF reboot before "):
                ordered.extend(boot)
        expected = ordered
        prefixes += ("HF BOOT ", "HF candidate ", "HF diagnostic ")
    observed = [line for line in messages.splitlines() if line.startswith(prefixes)]
    if len(observed) != len(expected):
        raise RuntimeError(f"Incomplete {label} control or unexpected result")
    for required, line in zip(expected, observed):
        matches = required.fullmatch(line) if isinstance(required, re.Pattern) else required == line
        if not matches:
            raise RuntimeError(f"Unexpected {label} evidence: {line}")


def check_vfs(messages, scenario="oem-tm2424", candidate=None):
    signed = "HF ok same signed Xiaomi dokan2.dll 2.1.0.1000"
    positive = [
        "HF VFS installed api=210 driver=400 device=True mounts=null/0",
        "HF VFS installed create=0", "HF VFS installed mounted=list/1",
        "HF VFS installed enumerated=1", "HF VFS installed read=HF01",
        re.compile(r"HF VFS installed write-readback=HF02 callbacks=[1-9]\d*/[1-9]\d*/[1-9]\d*"),
        "HF VFS installed released=null/0", "HF VFS complete installed",
    ]
    negative = [
        "HF VFS removed api=210 driver=0 device=False mounts=null/0",
        "HF VFS removed create=-3", "HF VFS complete removed",
    ]
    baseline = ["HF VFS baseline clean", signed, "HF VFS baseline api=210 driver=0 device=False mounts=null/0",
                "HF VFS baseline create=-3", "HF VFS complete baseline"]
    removal = ["HF reboot before checking VFS removal", "HF ok VFS removal checkpoint",
               "HF VFS registration absent image retained", signed, *negative]
    if scenario == "device-vfs":
        expected = [*baseline, "HF VFS only driver added", signed, *positive, "HF VFS only driver deleted", *removal]
    elif scenario == "device-vfs-restart":
        expected = ["HF VFS deployment previous", "HF VFS deployment upgraded", *baseline,
                    "HF ok VFS CLI install", "HF ok VFS installed readback", "HF VFS CLI installed",
                    "HF reboot before checking registered VFS", "HF ok VFS registered checkpoint",
                    "HF VFS deployment restarted", "HF VFS registered status=installed", signed, *positive,
                    "HF reboot before checking VFS MSI removal", "HF VFS MSI registration removed"]
    elif scenario == "device-vfs-cli":
        positive.insert(3, "HF VFS protected mount")
        expected = [*baseline, "HF ok VFS CLI install", "HF ok VFS installed readback", "HF VFS CLI installed",
                    signed, *positive, "HF ok VFS pending removal 3010", "HF ok VFS pending status",
                    "HF VFS detached after base services", *removal, "HF VFS reinstalled",
                    "HF reboot before checking VFS MSI removal", "HF VFS MSI registration removed"]
    elif scenario == "device-vfs-external":
        expected = [*baseline, "HF VFS external image protected", "HF VFS external service protected",
                    "HF reboot before checking VFS MSI removal", "HF VFS external registration retained"]
    else:
        expected = [
            "HF reboot before checking OEM installation",
            "HF ok VFS control guest", "HF ok VFS running before probe", signed, *positive,
            "HF OEM control installed TM2424", "HF OEM control uninstalled",
            "HF reboot before checking OEM removal",
            "HF ok VFS control guest", "HF ok VFS absent before control", signed, *negative,
        ]
    prefixes = ("HF VFS ", "HF ok VFS ", "HF ok same signed ", "HF reboot before ",
                "HF OEM control installed ", "HF OEM control uninstalled")
    control_evidence(messages, prefixes, expected, candidate, "VFS")


def run_checks(settings, target, startup_recovery=False):
    base = check_base(settings)
    if settings.scenario in ("oem-netfilter", "oem-tm2424"):
        return run_oem_control(settings, target, base)
    diagnostic = target.name.startswith("diag-")
    version = r"[0-9]+\.[0-9]+\.[0-9]+"
    local_rc = re.fullmatch(version + r"-rc\.[1-9][0-9]?", settings.version)
    if local_rc:
        if not diagnostic or settings.scenario in ("update", "recovery-064"):
            raise ValueError("Local RC requires a diagnostic-only non-update scenario")
    elif not re.fullmatch(version, settings.version):
        raise ValueError("Invalid package version")
    candidate = None
    expected_assets = None
    if settings.scenario in (*DEVICE_VFS, "reentry"):
        expected_base = "11" if settings.scenario == "reentry" else "11-device"
        if (settings.base_key != expected_base or settings.tier != "primary" or not settings.installer
                or not settings.accept_xiaomi_terms or startup_recovery):
            raise ValueError(f"Expected {expected_base} and accepted primary installer")
        if not local_rc:
            if diagnostic or settings.scenario not in CANDIDATE_CONTROLS:
                raise ValueError("Expected local RC diagnostic or supported candidate control")
            candidate, expected_assets = candidate_source(Path(settings.packages), settings.version)
    if startup_recovery:
        if not diagnostic and os.environ.get("HF_LAB_PHASE") != "candidate":
            raise ValueError("Startup recovery requires candidate or diagnostic-only local RC")
        if (settings.scenario not in ("managed", "takeover") or settings.os != "11"
                or settings.tier != "primary" or not settings.installer
                or (diagnostic and not local_rc)):
            raise ValueError("Expected Win11 primary managed/takeover candidate or diagnostic-only local RC")
    build = settings.build
    packages = Path(settings.packages)
    prefix = f"HyperFluent-{settings.version}-win-x64"
    files = {
        "Guest.ps1": guest_script("Guest.ps1", settings),
        "Ui.ps1": b"\xef\xbb\xbf" + (HERE / "Ui.ps1").read_bytes(),
        "Deployment.ps1": guest_script("Deployment.ps1", settings),
        "Payload.ps1": guest_script("Payload.ps1", settings),
        "PackageVersion.ps1": b"\xef\xbb\xbf" + (HERE.parents[1] / "eng/PackageVersion.ps1").read_bytes(),
        "Runtime.ps1": b"\xef\xbb\xbf" + (HERE / "Runtime.ps1").read_bytes(),
        "Inventory.ps1": b"\xef\xbb\xbf" + (HERE / "Inventory.ps1").read_bytes(),
        "Pickers.ps1": b"\xef\xbb\xbf" + (HERE / "Pickers.ps1").read_bytes(),
        "Version.txt": settings.version.encode("ascii"),
        "Scenario.txt": settings.scenario.encode("ascii"),
        "Candidate.msi": packages / (prefix + ".msi"),
        "Candidate.zip": packages / (prefix + ".zip"),
    }
    if settings.evaluation:
        files["Evaluation.json"] = json.dumps(settings.evaluation).encode("ascii")
    if settings.scenario in ("lifecycle", "update", "managed-upgrade", "takeover-upgrade", "recovery-064", "device-vfs-restart"):
        files["Previous.msi"] = Path(settings.previous)
    if startup_recovery or settings.scenario == "takeover-upgrade":
        files["StartupRecovery.ps1"] = guest_script("StartupRecovery.ps1", settings)
    if settings.scenario == "reentry":
        files["Reentry.ps1"] = guest_script("Reentry.ps1", settings)
    if settings.scenario in DEVICE_VFS:
        files["DeviceVfs.ps1"] = guest_script("DeviceVfs.ps1", settings)
        files["OemVfs.cs"] = (HERE / "OemVfs.cs").read_bytes()
    if candidate:
        files["Candidate.txt"] = candidate.encode("ascii")
    if diagnostic:
        script = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=HERE, text=True).strip()
        if local_rc:
            source = f"diagnostic scripts={script} local={settings.version}"
        else:
            manifest = json.loads((packages / "release-manifest.json").read_text(encoding="utf-8-sig"))
            source = (f"diagnostic scripts={script} product={manifest['sourceCommit']} "
                      f"run={manifest['sourceRunId']} attempt={manifest['sourceAttempt']}")
        files["Source.txt"] = source.encode("ascii")
    if settings.scenario in ("update", "recovery-064", "takeover-upgrade"):
        files["Update.ps1"] = guest_script("Update.ps1", settings)
    if settings.scenario == "update":
        files["Offline.dll"] = Path(settings.fixture)
    if settings.scenario == "recovery-064":
        if not diagnostic or settings.base_key != "11" or settings.version != "0.6.4" or settings.fixture:
            raise ValueError("Recovery requires a diagnostic-only 0.6.4 standard Win11 guest without a fixture")
        files["Recovery064.ps1"] = guest_script("Recovery064.ps1", settings)
        for label, directory in zip(("Review", "Mixed"), settings.old_builds, strict=True):
            for ext in (".msi", ".zip"):
                files[label + ext] = Path(directory) / (prefix + ext)
    settings.runtime = None
    if settings.installer:
        files["Xiaomi.exe"] = Path(settings.installer)
        profiles = json.loads((HERE.parents[1] / "compatibility/runtimes.json").read_text(encoding="utf-8"))
        settings.runtime = next(item["version"] for item in profiles if item["tier"] == settings.tier)
        files["Runtime.txt"] = settings.runtime.encode()
    if settings.redist:
        files["VcRedist.exe"] = Path(settings.redist)
    if settings.scenario == "coexist":
        files["WebView.zip"] = Path(settings.webview)
    messages = run_overlay(settings, target, base, files)
    check_result(messages, settings.scenario, settings.version, build, diagnostic, startup_recovery, candidate)
    if settings.scenario in DEVICE_VFS:
        check_vfs(messages, settings.scenario, candidate)
    if not diagnostic:
        write_receipt(target, settings, build, packages, messages, startup_recovery, expected_assets)
    if settings.discard:
        (target / "test.iso").unlink()
        (target / "disk.qcow2").unlink()


def check_result(messages, scenario, version, build, diagnostic, startup_recovery, candidate=None):
    lines = messages.splitlines()
    if scenario in ("oem-netfilter", "oem-tm2424"):
        observed = [line for line in lines if line.startswith(("HF OEM control ", "HF reboot before "))]
        expected = ["HF OEM control clean", "HF OEM control running", "HF OEM control uninstalled",
                    "HF reboot before checking OEM removal"]
        if scenario == "oem-tm2424":
            expected[1:2] = ["HF reboot before checking OEM installation", "HF OEM control installed TM2424"]
        if (not diagnostic or observed[:-1] != expected
                or observed[-1] not in ("HF OEM control removed", "HF OEM control retained")):
            raise RuntimeError("Incomplete OEM netfilter2 control")
    if scenario == "reentry":
        expected = ["HF reentry deployment interrupted", "HF reentry deployment recovered",
                    "HF reentry repair protected", "HF reentry repair recovered",
                    "HF reentry removal interrupted", "HF reentry removal resumed",
                    "HF reboot before reentry cleanup check", "HF reentry cleanup verified"]
        control_evidence(messages, ("HF reentry ", "HF reboot before "), expected, candidate, "reentry")
    if startup_recovery:
        stages = ["baseline", "installed", "deployed"] if scenario == "managed" else [
            "baseline", "official-installed", "installed"]
        stages.extend(["configured", f"startup recovery verified {scenario}", "after-startup-recovery",
                       "reboot before checking enabled login startup", f"login enabled verified {scenario}",
                       "after-login-enabled", "reboot before checking disabled login startup",
                       f"login disabled verified {scenario}", "after-login-disabled", "before-uninstall"])
        if scenario == "managed":
            stages.append("uninstall-missing-source")
        restarted = scenario == "managed" and "HF pending removal, reboot requested" in lines
        stages.extend(["after-uninstall-restart" if restarted else "after-uninstall",
                       f"ownership verified {scenario}"])
        observed = []
        for line in lines:
            if line.startswith("HF ownership stage "):
                match = re.fullmatch(r"HF ownership stage ([a-z-]+) hf=\d+ hfTasks=\d+ oem=\d+ oemTasks=\d+", line)
                if not match:
                    raise RuntimeError("Invalid ownership stage")
                observed.append(match[1])
            elif line.startswith(("HF startup recovery verified ", "HF login enabled verified ",
                                  "HF login disabled verified ", "HF ownership verified ",
                                  "HF reboot before checking enabled login", "HF reboot before checking disabled login")):
                observed.append(line[3:])
        if observed != stages:
            raise RuntimeError("Missing startup recovery evidence or invalid stage order")
    marker = "HF DIAGNOSTIC PASS" if diagnostic else "HF PASS"
    passed = [line for line in lines if line.startswith(("HF PASS ", "HF DIAGNOSTIC PASS "))]
    if "HF FAIL" in messages or passed != [f"{marker} {scenario} {version} {build}"] or lines[-1:] != passed:
        raise RuntimeError("Missing complete guest result")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["prepare", "check", "run"])
    parser.add_argument("os", choices=["10", "11"])
    parser.add_argument("--accept-evaluation-terms", action="store_true")
    parser.add_argument("--accept-xiaomi-terms", action="store_true")
    parser.add_argument("--accel", default=DEFAULT_ACCEL)
    parser.add_argument("--cpu")
    parser.add_argument("--timeout", type=int, default=2400)
    parser.add_argument("--name")
    parser.add_argument("--base")
    parser.add_argument("--packages")
    parser.add_argument("--previous")
    parser.add_argument("--old-builds", nargs=2, metavar=("REVIEW", "MIXED"))
    parser.add_argument("--fixture")
    parser.add_argument("--installer")
    parser.add_argument("--tier", choices=["primary", "compatible"], default="primary")
    parser.add_argument("--discard", action="store_true")
    parser.add_argument("--startup-recovery", action="store_true")
    parser.add_argument("--vfs-probe", action="store_true")
    parser.add_argument("--redist")
    parser.add_argument("--webview")
    parser.add_argument("--version")
    parser.add_argument("--scenario", choices=[
        "lifecycle", "clean", "interrupt", "pickers", "managed", "account", "device", "takeover",
        "coexist", "update", "managed-upgrade", "takeover-upgrade", "recovery-064", "reentry", "oem-netfilter", "oem-tm2424", *DEVICE_VFS,
    ], default="lifecycle")
    settings = parser.parse_args()
    if settings.vfs_probe and settings.scenario != "oem-tm2424":
        parser.error("--vfs-probe requires the TM2424 OEM control")
    if settings.scenario in ("recovery-064", "reentry", "oem-netfilter", "oem-tm2424", *DEVICE_VFS) and settings.action != "run":
        parser.error("Recovery is a run-only diagnostic")
    if settings.action == "run" and settings.scenario in ("managed-upgrade", "takeover-upgrade"):
        if settings.tier != "primary" or settings.fixture or (settings.version == "0.6.4" and not settings.redist):
            parser.error("Deployment upgrade requires primary, no fixture and the baseline prerequisites")
    configure_guest(settings)
    if settings.action == "check":
        if not settings.base:
            parser.error("check requires --base")
        check_base(settings)
        return
    if not settings.name:
        parser.error("prepare and run require --name")
    if settings.action == "run":
        required = {"--base": settings.base}
        if settings.scenario not in ("oem-netfilter", "oem-tm2424"):
            required.update({"--packages": settings.packages, "--version": settings.version})
        if settings.scenario in ("lifecycle", "update", "managed-upgrade", "takeover-upgrade", "recovery-064", "device-vfs-restart"):
            required["--previous"] = settings.previous
        if settings.scenario == "recovery-064":
            required["--old-builds"] = settings.old_builds
            required["--redist"] = settings.redist
        if settings.scenario == "update":
            required["--fixture"] = settings.fixture
        if settings.scenario in ("managed", "account", "device", "takeover", "coexist", "managed-upgrade",
                                 "takeover-upgrade", "reentry", "oem-netfilter", "oem-tm2424", *DEVICE_VFS):
            required["--installer"] = settings.installer
            required["--accept-xiaomi-terms"] = settings.accept_xiaomi_terms
        if settings.scenario == "coexist":
            required["--webview"] = settings.webview
        missing = [name for name, value in required.items() if not value]
        if missing:
            raise ValueError("Missing required arguments: " + ", ".join(missing))
    settings.exe = Path("qemu/qemu-system-x86_64.exe").resolve(strict=True)
    settings.img = Path("qemu/qemu-img.exe").resolve(strict=True)
    settings.share = Path("qemu/share").resolve(strict=True)
    target = Path(settings.name).resolve()
    if target.parent != Path.cwd() or target.exists():
        raise ValueError("Choose a new lab subdirectory")
    target.mkdir()
    if settings.action == "prepare":
        discs = prepare(settings, target)
        try:
            messages = launch(settings, target, discs)
        finally:
            (target / "setup.iso").unlink()
        if base_markers(messages) != [settings.ready]:
            raise RuntimeError(f"Expected Windows setup receipt: {settings.ready}")
        (target / "ready").write_text(json.dumps(base_record(settings)), encoding="ascii")
    else:
        run_checks(settings, target, settings.startup_recovery)


if __name__ == "__main__":
    main()
