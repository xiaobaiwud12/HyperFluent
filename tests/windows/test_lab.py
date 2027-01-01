import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import lab


def guest(os_version, scenario, action="run", accel=lab.DEFAULT_ACCEL, cpu=None):
    settings = SimpleNamespace(os=os_version, scenario=scenario, action=action, accel=accel, cpu=cpu,
                               exe="qemu", share=Path("share"))
    lab.configure_guest(settings)
    return settings


class LabRoles(unittest.TestCase):
    def test_setup_and_test_hardware(self):
        for os_version in ("10", "11"):
            for scenario in ("clean", "takeover", "coexist", "device"):
                with self.subTest(os=os_version, scenario=scenario):
                    prepare = guest(os_version, scenario, "prepare", "whpx")
                    run = guest(os_version, scenario, "run", "whpx")
                    setup = lab.qemu_command(prepare, ["windows.iso", "setup.iso"])
                    test = lab.qemu_command(run, ["test.iso"])
                    # Ignore only the media paths and the one-time setup boot order.
                    self.assertEqual(setup[-2:], ["-boot", "order=c,once=d"])
                    self.assertEqual(setup[:-6], test[:-4])
                    for command in (setup, test):
                        self.assertEqual(command[command.index("-cpu") + 1],
                                         "host,cet-ss=off" if os_version == "10" else "host")
                        self.assertEqual(command.count("-drive"), 5)
                        for index in (1, 2):
                            self.assertTrue(any("media=cdrom" in arg and f"index={index}" in arg
                                                and "readonly=on" in arg for arg in command))
                    oem = scenario != "clean"
                    vendor, board = ("Xiaomi", "TM2420") if oem else ("QEMU", "HF-Board")
                    serial = "HyperFluent/Disposable" if scenario == "device" else "HyperFluentDisposable"
                    self.assertIn(f"type=1,manufacturer={vendor},product=HF-LAB,serial={serial}", test)
                    self.assertIn(f"type=2,manufacturer={vendor},product={board},serial=DisposableBoard", test)
                    self.assertEqual(test[test.index("-nic") + 1], "user,model=e1000,restrict=on" if oem else "none")
                    for script in ("Init.ps1", "Boot.ps1", "Guest.ps1"):
                        text = lab.guest_script(script, run).decode("utf-8-sig")
                        self.assertIn(f"SerialNumber -cne '{serial}'", text)
                        self.assertNotIn("__LAB_", text)

    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.base = Path(directory.name)
        for name in ("disk.qcow2", "vars.fd"):
            (self.base / name).write_bytes(b"fixture")

    def write_base(self, record, marker):
        (self.base / "ready").write_text(record, encoding="ascii")
        (self.base / "serial.log").write_text(marker + "\n", encoding="ascii")

    def check(self, scenario, os_version="11", **options):
        settings = guest(os_version, scenario, "check", **options)
        settings.base = self.base
        self.assertEqual(lab.check_base(settings), self.base.resolve())

    def test_only_takeover_and_coexist_share_an_oem_base(self):
        for scenario, key in (("clean", "11"), ("takeover", "11-oem"), ("device", "11-device")):
            prepared = guest("11", scenario, "prepare")
            self.assertEqual(prepared.base_key, key)
            self.write_base(json.dumps(lab.base_record(prepared)), prepared.ready)
            self.check(scenario)
            if scenario == "takeover":
                self.check("coexist")
            for other in {"clean", "takeover", "device"} - {scenario}:
                with self.assertRaises(ValueError):
                    self.check(other)
            with self.assertRaises(ValueError):
                self.check(scenario, "10")
            with self.assertRaises(ValueError):
                self.check(scenario, cpu="different")

    def test_reject_mixed_records_and_old_device_bases(self):
        oem = guest("11", "coexist")
        device = guest("11", "device")
        self.write_base(json.dumps(lab.base_record(oem)), device.ready)
        for scenario in ("coexist", "device"):
            with self.assertRaises(ValueError):
                self.check(scenario)
        self.write_base(json.dumps(lab.base_record(oem)), oem.ready + "\n" + oem.ready)
        with self.assertRaises(ValueError):
            self.check("coexist")
        self.write_base("26100", "HF BASE READY 26100 device")
        with self.assertRaises(ValueError):
            self.check("device")
        self.write_base("26100", "HF BASE READY 26100")
        self.check("account")
        with self.assertRaises(ValueError):
            self.check("takeover")

    @patch.object(lab.time, "time", return_value=1000)
    def test_temporary_evaluation_bound_to_approved_base_and_interval(self, _clock):
        (self.base / "evaluations").mkdir()
        self.base = self.base / "win10"
        self.base.mkdir()
        for name in ("disk.qcow2", "vars.fd"):
            (self.base / name).write_bytes(b"fixture")
        self.write_base("19044", "HF BASE READY 19044")
        events = [{"event": "RTC_CHANGE", "timestamp": {"seconds": 900}},
                  {"event": "SHUTDOWN", "timestamp": {"seconds": 950}, "data": {"reason": "guest-shutdown"}}]
        (self.base / "events.log").write_text("\n".join(map(json.dumps, events)))
        approval = {"base": self.base.name, "baseKey": "10", "build": "19044",
                    "approved": True, "source": self.base.name, "installDate": 925, "until": 1100}
        path = self.base.parent / "evaluations/win10.json"
        path.write_text(json.dumps(approval))
        self.check("clean", "10")
        for bad in ({"approved": False}, {"base": "other"}, {"baseKey": "10-oem"}, {"build": "26100"},
                    {"source": ".."}, {"installDate": 875}, {"until": 1000}, {"until": 925 + 91 * 86400}):
            path.write_text(json.dumps({**approval, **bad}))
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                self.check("clean", "10")

    @patch.object(lab.time, "time", return_value=1000)
    def test_aborted_run_cannot_pass(self, _clock):
        reset = {"event": "RESET", "data": {"reason": "guest-reset"}}
        stop = {"event": "SHUTDOWN", "data": {"reason": "guest-shutdown"}}
        boot = "HF BOOT 19044\nHF evaluation until 1100\n"
        lab.check_shutdown([reset, stop], boot + "HF reboot requested\n" + boot, "run")
        for events, log in (([], boot), ([reset, stop], boot), ([stop], boot + boot),
                            ([stop], boot.replace("1100", "1000"))):
            with self.assertRaises(RuntimeError):
                lab.check_shutdown(events, log, "run")

    def test_recovery_only_uses_diagnostic_guest_and_unmodified_assets(self):
        settings = guest("11", "recovery-064")
        self.write_base("26100", "HF BASE READY 26100")
        settings.base = settings.packages = self.base
        settings.version, settings.previous, settings.redist = "0.6.4", "stable.msi", "vc.exe"
        settings.old_builds = ["review", "mixed"]
        settings.fixture = settings.installer = None
        settings.img, settings.discard = "qemu-img", False
        manifest = {"sourceCommit": "product", "sourceRunId": "123", "sourceAttempt": "1"}
        (self.base / "release-manifest.json").write_text(json.dumps(manifest))
        target = self.base / "diag-recovery"
        target.mkdir()
        with (patch.object(lab, "disc") as disc, patch.object(lab, "launch") as launch,
              patch.object(lab, "write_receipt") as receipt, patch.object(lab.subprocess, "run"),
              patch.object(lab.subprocess, "check_output", return_value="scripts")):
            for name, version, fixture in (("candidate", "0.6.4", None), ("diag-recovery", "0.6.5", None),
                                           ("diag-recovery", "0.6.4", "offline.dll")):
                settings.version, settings.fixture = version, fixture
                with self.assertRaisesRegex(ValueError, "diagnostic-only"):
                    lab.run_checks(settings, self.base / name)
            disc.assert_not_called()
            settings.fixture = None
            launch.return_value = "HF DIAGNOSTIC PASS recovery-064 0.6.4 26100\n"
            lab.run_checks(settings, target)
            files = disc.call_args.args[2]
            self.assertIn("Recovery064.ps1", files)
            self.assertIn("Source.txt", files)
            self.assertNotIn("Offline.dll", files)
            self.assertEqual(files["Previous.msi"], Path("stable.msi"))
            self.assertEqual(files["VcRedist.exe"], Path("vc.exe"))
            for title, directory in (("Review", Path("review")), ("Mixed", Path("mixed")), ("Candidate", self.base)):
                for ext in (".msi", ".zip"):
                    self.assertEqual(files[title + ext], directory / ("HyperFluent-0.6.4-win-x64" + ext))
            receipt.assert_not_called()

    def test_no_snapshot_after_diagnostic_pass_during_shutdown(self):
        settings = guest("11", "takeover")
        settings.timeout = 60
        messages = "HF BOOT 26100\nHF DIAGNOSTIC PASS takeover 0.6.7-rc.4 26100\n"
        (self.base / "serial.log").write_text(messages, encoding="ascii")
        with (patch.object(lab.subprocess, "Popen") as popen,
              patch.object(lab.time, "monotonic", side_effect=[0, 15]),
              patch.object(lab.time, "sleep") as sleep):
            process = popen.return_value.__enter__.return_value
            process.poll.side_effect = [None, 0, 0]
            process.returncode = 0
            shutdown = {"event": "SHUTDOWN", "data": {"reason": "guest-shutdown"}}
            def finish(_):
                popen.call_args.kwargs["stdout"].write(json.dumps(shutdown).encode())
            sleep.side_effect = finish
            self.assertEqual(lab.launch(settings, self.base, []), messages)
            commands = [json.loads(call.args[0])["execute"] for call in process.stdin.write.call_args_list]
            self.assertEqual(commands, ["qmp_capabilities"])

    def test_startup_recovery_needs_fault_evidence_and_never_writes_a_receipt(self):
        settings = guest("11", "managed")
        self.write_base(json.dumps(lab.base_record(settings)), settings.ready)
        settings.base = settings.packages = self.base
        settings.tier, settings.installer, settings.redist = "primary", "original.exe", None
        settings.img, settings.discard = "qemu-img", False
        target = self.base / "diag-startup"
        target.mkdir()
        with (patch.object(lab, "disc") as disc, patch.object(lab, "launch") as launch,
              patch.object(lab, "write_receipt") as receipt, patch.object(lab.subprocess, "run")):
            settings.version = "0.6.7"
            with self.assertRaisesRegex(ValueError, "diagnostic-only"):
                lab.run_checks(settings, target, startup_recovery=True)
            settings.version = "0.6.7-rc.2"
            with self.assertRaisesRegex(ValueError, "diagnostic-only"):
                lab.run_checks(settings, self.base / "candidate", startup_recovery=True)
            disc.assert_not_called()
            result = "HF DIAGNOSTIC PASS managed 0.6.7-rc.2 26100\n"
            launch.return_value = result
            with self.assertRaisesRegex(RuntimeError, "Missing startup recovery evidence"):
                lab.run_checks(settings, target, startup_recovery=True)
            launch.return_value = self.recovery_trace("managed") + result
            lab.run_checks(settings, target, startup_recovery=True)
            self.assertIn("StartupRecovery.ps1", disc.call_args.args[2])
            receipt.assert_not_called()

    @staticmethod
    def recovery_trace(scenario):
        def owner(stage):
            return f"HF ownership stage {stage} hf=0 hfTasks=0 oem=0 oemTasks=0\n"

        trace = owner("baseline")
        if scenario == "takeover":
            trace += owner("official-installed")
        trace += owner("installed")
        if scenario == "managed":
            trace += owner("deployed")
        trace += owner("configured") + f"HF startup recovery verified {scenario}\n" + owner("after-startup-recovery")
        for case in ("enabled", "disabled"):
            trace += f"HF reboot before checking {case} login startup\nHF login {case} verified {scenario}\n"
            trace += owner("after-login-" + case)
        trace += owner("before-uninstall")
        if scenario == "managed":
            trace += owner("uninstall-missing-source")
        return trace + owner("after-uninstall") + f"HF ownership verified {scenario}\n"

    def test_candidate_recovery_receipt_requires_ordered_complete_evidence(self):
        for scenario in ("managed", "takeover"):
            settings = guest("11", scenario)
            self.write_base(json.dumps(lab.base_record(settings)), settings.ready)
            settings.base = settings.packages = self.base
            settings.version, settings.name, settings.previous = "0.6.7", scenario, None
            settings.tier, settings.installer, settings.redist = "primary", "original.exe", None
            settings.img, settings.discard = "qemu-img", False
            target = self.base / scenario
            target.mkdir()
            for extension in ("msi", "zip"):
                (self.base / f"HyperFluent-0.6.7-win-x64.{extension}").write_bytes(b"mock")
            receipt = target / "acceptance-receipt.json"
            with (patch.object(lab, "disc") as disc, patch.object(lab, "launch") as launch,
                  patch.object(lab.subprocess, "run"),
                  patch.dict(lab.os.environ, HF_LAB_PHASE="published", HF_SOURCE_COMMIT="a" * 40)):
                with self.assertRaises(ValueError):
                    lab.run_checks(settings, target, True)
                lab.os.environ["HF_LAB_PHASE"] = "candidate"
                trace = self.recovery_trace(scenario).splitlines(keepends=True)
                result = f"HF PASS {scenario} 0.6.7 26100\n"
                for broken in (trace[::-1], trace * 2, *(trace[:i] + trace[i+1:] for i in range(len(trace)))):
                    launch.return_value = "".join(broken) + result
                    with self.assertRaises(RuntimeError):
                        lab.run_checks(settings, target, True)
                    self.assertFalse(receipt.exists())
                launch.return_value = "".join(trace) + result
                if scenario == "managed":
                    launch.return_value = launch.return_value.replace("HF ownership stage after-uninstall ",
                        "HF pending removal, reboot requested\nHF ownership stage after-uninstall-restart ")
                lab.run_checks(settings, target, True)
                self.assertNotIn("Source.txt", disc.call_args.args[2])
                self.assertIn("Inventory.ps1", disc.call_args.args[2])
                self.assertIs(json.loads(receipt.read_text(encoding="utf-8"))["startupRecovery"], True)

    def test_local_rc_diagnostics_require_diag_target_and_exclude_update(self):
        target = self.base / "diag-local"
        target.mkdir()
        with (patch.object(lab, "disc") as disc, patch.object(lab, "launch") as launch,
              patch.object(lab, "write_receipt") as receipt, patch.object(lab.subprocess, "run"),
              patch.object(lab.subprocess, "check_output", return_value="a" * 40)):
            for scenario, tier in (("lifecycle", "primary"), ("managed-upgrade", "primary"),
                                   ("takeover-upgrade", "primary"), ("device", "primary"),
                                   ("account", "primary"), ("managed", "primary"), ("managed", "compatible")):
                settings = guest("11", scenario)
                self.write_base(json.dumps(lab.base_record(settings)), settings.ready)
                settings.base = settings.packages = self.base
                settings.version, settings.tier = "0.6.7-rc.4", tier
                settings.previous, settings.redist = "stable.msi", None
                settings.installer = None if scenario == "lifecycle" else "original.exe"
                settings.img, settings.discard = "qemu-img", False
                launch.return_value = f"HF DIAGNOSTIC PASS {scenario} 0.6.7-rc.4 26100\n"
                lab.run_checks(settings, target)
                files = disc.call_args.args[2]
                self.assertEqual(files["Source.txt"], b"diagnostic scripts=" + b"a" * 40 + b" local=0.6.7-rc.4")
                self.assertEqual(files["Candidate.zip"].name, "HyperFluent-0.6.7-rc.4-win-x64.zip")
                if settings.installer:
                    self.assertEqual(files["Runtime.txt"], b"6.0.2.47" if tier == "primary" else b"6.0.0.39")
                with self.assertRaises(ValueError):
                    lab.run_checks(settings, self.base / "formal")
            disc.reset_mock()
            settings.scenario = "update"
            for version in ("0.6.7-rc.1", "0.6.7-rc.0", "0.6.7-rc.100"):
                settings.version = version
                with self.assertRaises(ValueError):
                    lab.run_checks(settings, target)
            settings.version = "0.6.7"
            with self.assertRaises(FileNotFoundError):
                lab.run_checks(settings, target)
            disc.assert_not_called()
            receipt.assert_not_called()

    def assert_candidate_control(self, settings, stages):
        settings.version = "0.6.7"
        settings.previous = None
        settings.name = "candidate-" + settings.scenario
        target = self.base / settings.name
        target.mkdir()
        receipt = target / "acceptance-receipt.json"
        for ext in ("msi", "zip"):
            (self.base / f"HyperFluent-0.6.7-win-x64.{ext}").write_bytes(ext.encode())
        commit = "b" * 40
        tag = "v0.6.7-rc.1"
        identity = f"candidate {tag} commit={commit} run=123 attempt=1"
        manifest = {"schema": 2, "version": settings.version, "sourceCommit": commit, "sourceRunId": "123",
                    "sourceAttempt": "1", "assets": lab.package_assets(self.base, settings.version)}
        path = self.base / "release-manifest.json"
        path.write_text(json.dumps(manifest))
        env = {"HF_LAB_PHASE": "candidate", "HF_SOURCE_COMMIT": commit, "HF_SOURCE_RUN_ID": "123",
               "HF_SOURCE_ATTEMPT": "1", "HF_RELEASE_TAG": tag}
        boot = ["HF BOOT 26100", "HF " + identity]
        trace = boot.copy()
        for line in stages:
            trace.append(line)
            if line.startswith("HF reboot before "):
                trace.extend(boot)
        trace.append(f"HF PASS {settings.scenario} 0.6.7 26100")
        with (patch.dict(lab.os.environ, env), patch.object(lab, "run_overlay") as overlay,
              patch.object(lab.subprocess, "check_output", return_value=commit)):
            for key, value in (("HF_LAB_PHASE", "published"), ("HF_SOURCE_COMMIT", "a" * 40),
                               ("HF_SOURCE_RUN_ID", ""), ("HF_SOURCE_ATTEMPT", "2"), ("HF_RELEASE_TAG", "v0.6.7")):
                with patch.dict(lab.os.environ, {key: value}), self.assertRaises(ValueError):
                    lab.run_checks(settings, target)
            for scenario in ("device-vfs", "device-vfs-restart"):
                with patch.object(settings, "scenario", scenario), self.assertRaises(ValueError):
                    lab.run_checks(settings, target)
            path.write_text(json.dumps(dict(manifest, assets=manifest["assets"][:1])))
            with self.assertRaises(ValueError):
                lab.run_checks(settings, target)
            path.write_text(json.dumps(manifest))
            overlay.assert_not_called()
            for broken in (trace[1:], trace[:1] + trace[2:], trace[:-3] + trace[-2:],
                           trace[:2] + trace[3:4] + trace[2:3] + trace[4:], trace[:-1] + ["HF DIAGNOSTIC PASS"]):
                overlay.return_value = "\n".join(broken)
                with self.assertRaises(RuntimeError):
                    lab.run_checks(settings, target)
                self.assertFalse(receipt.exists())
            overlay.return_value = "\n".join(trace)
            with patch.object(lab, "package_assets", side_effect=[manifest["assets"], []]), self.assertRaises(RuntimeError):
                lab.run_checks(settings, target)
            self.assertFalse(receipt.exists())
            lab.run_checks(settings, target)
            files = overlay.call_args.args[3]
            self.assertNotIn("Source.txt", files)
            self.assertEqual(files["Candidate.txt"], identity.encode())
            record = json.loads(receipt.read_text())
            self.assertEqual(record["guest"]["receipt"], trace[-1])
            self.assertEqual(record["phase"], "candidate")
            self.assertEqual(record["assets"], manifest["assets"])

    def test_reentry_requires_primary_and_all_fault_boundaries(self):
        settings = guest("11", "reentry")
        self.write_base(json.dumps(lab.base_record(settings)), settings.ready)
        settings.base = settings.packages = self.base
        settings.version, settings.tier = "0.6.7-rc.5", "primary"
        settings.installer, settings.accept_xiaomi_terms = "original.exe", True
        settings.img, settings.discard, settings.redist = "qemu-img", False, None
        target = self.base / "diag-reentry"
        target.mkdir()
        trace = ["HF reentry deployment interrupted", "HF reentry deployment recovered",
                 "HF reentry repair protected", "HF reentry repair recovered",
                 "HF reentry removal interrupted", "HF reentry removal resumed",
                 "HF reboot before reentry cleanup check", "HF reentry cleanup verified",
                 "HF DIAGNOSTIC PASS reentry 0.6.7-rc.5 26100"]
        with (patch.object(lab, "disc") as disc, patch.object(lab, "launch") as launch,
              patch.object(lab, "write_receipt") as receipt, patch.object(lab.subprocess, "run"),
              patch.object(lab.subprocess, "check_output", return_value="a" * 40)):
            for key, bad in (("tier", "compatible"), ("version", "0.6.7"), ("base_key", "11-oem"),
                             ("installer", None), ("accept_xiaomi_terms", False)):
                with patch.object(settings, key, bad), self.assertRaises(ValueError):
                    lab.run_checks(settings, target)
            with self.assertRaises(ValueError):
                lab.run_checks(settings, self.base / "formal")
            disc.assert_not_called()
            for broken in (trace[::-1], trace[:1] + trace, trace[:-1] + ["HF PASS reentry 0.6.7-rc.5 26100"],
                           *(trace[:i] + trace[i+1:] for i in range(len(trace)))):
                launch.return_value = "\n".join(broken)
                with self.assertRaises(RuntimeError):
                    lab.run_checks(settings, target)
            launch.return_value = "\n".join(trace)
            lab.run_checks(settings, target)
            files = disc.call_args.args[2]
            self.assertEqual(files["Runtime.txt"], b"6.0.2.47")
            self.assertIn("Source.txt", files)
            self.assertNotIn("StartupRecovery.ps1", files)
            self.assertIn("Reentry.ps1", files["Guest.ps1"].decode("utf-8-sig"))
            script = files["Reentry.ps1"].decode("utf-8-sig")
            for marker in trace[:-1]:
                if marker.startswith("HF reentry "):
                    self.assertIn("Write-Stage '" + marker[3:] + "'", script)
            receipt.assert_not_called()
        self.assert_candidate_control(settings, trace[:-1])

    def test_oem_netfilter_is_an_isolated_original_only_control(self):
        settings = guest("11", "oem-netfilter")
        self.assertEqual(settings.base_key, "11-oem")
        self.write_base(json.dumps(lab.base_record(settings)), settings.ready)
        settings.base, settings.tier = self.base, "primary"
        settings.installer, settings.accept_xiaomi_terms = "original.exe", True
        settings.discard = settings.startup_recovery = False
        settings.packages = settings.version = settings.previous = settings.old_builds = None
        settings.fixture = settings.webview = settings.redist = None
        target = self.base / "diag-netfilter"
        trace = ["HF OEM control clean", "HF OEM control running", "HF OEM control uninstalled",
                 "HF reboot before checking OEM removal", "HF OEM control retained",
                 "HF DIAGNOSTIC PASS oem-netfilter 6.0.2.47 26100"]
        with (patch.object(lab, "run_overlay") as overlay, patch.object(lab, "write_receipt") as receipt,
              patch.object(lab.subprocess, "check_output", return_value="a" * 40)):
            for key, bad in (("base_key", "11-device"), ("base_key", "10-oem"), ("tier", "compatible"),
                             ("installer", None), ("accept_xiaomi_terms", False), ("packages", self.base),
                             ("version", "0.6.7"), ("startup_recovery", True), ("previous", "previous.msi")):
                with patch.object(settings, key, bad), self.assertRaises(ValueError):
                    lab.run_checks(settings, target)
            with self.assertRaises(ValueError):
                lab.run_checks(settings, self.base / "formal")
            overlay.assert_not_called()
            for broken in (trace[::-1], trace[:1] + trace, trace[:-1] + ["HF PASS oem-netfilter 6.0.2.47 26100"],
                           *(trace[:i] + trace[i+1:] for i in range(len(trace)))):
                overlay.return_value = "\n".join(broken)
                with self.assertRaises(RuntimeError):
                    lab.run_checks(settings, target)
            for result in ("retained", "removed"):
                trace[-2] = f"HF OEM control {result}"
                overlay.return_value = "\n".join(trace)
                lab.run_checks(settings, target)
            files = overlay.call_args.args[3]
            self.assertEqual([name for name in files if name.endswith((".msi", ".zip", ".exe"))], ["Xiaomi.exe"])
            self.assertEqual(files["Xiaomi.exe"], Path(settings.installer))
            self.assertEqual(files["Version.txt"], files["Runtime.txt"])
            self.assertEqual(files["Runtime.txt"], b"6.0.2.47")
            self.assertIn("OemNetFilter.ps1", files["Guest.ps1"].decode("utf-8-sig"))
            self.assertIn("OemNetFilter.ps1", files)
            self.assertIn("Source.txt", files)
            receipt.assert_not_called()

    def test_tm2424_only_overrides_overlay_board_and_requires_two_restarts(self):
        settings = guest("11", "oem-tm2424")
        base = lab.base_record(settings)
        self.write_base(json.dumps(base), settings.ready)
        settings.base, settings.tier = self.base, "primary"
        settings.installer, settings.accept_xiaomi_terms = "original.exe", True
        settings.discard = settings.startup_recovery = False
        settings.packages = settings.version = settings.previous = settings.old_builds = None
        settings.fixture = settings.redist = settings.webview = None
        trace = ["HF OEM control clean", "HF reboot before checking OEM installation",
                 "HF OEM control installed TM2424", "HF OEM control uninstalled",
                 "HF reboot before checking OEM removal", "HF OEM control retained",
                 "HF DIAGNOSTIC PASS oem-tm2424 6.0.2.47 26100"]
        with (patch.object(lab, "run_overlay", return_value="\n".join(trace)) as overlay,
              patch.object(lab.subprocess, "check_output", return_value="a" * 40)):
            lab.run_checks(settings, self.base / "diag-tm2424")
            files = overlay.call_args.args[3]
            self.assertIn("TM2424", files["Guest.ps1"].decode("utf-8-sig"))
            self.assertEqual(settings.hardware, [arg.replace("TM2420", "TM2424")
                                                 for arg in guest("11", "takeover").hardware])
            self.assertIn("TM2420", (self.base / "ready").read_text())
            self.assertEqual(files["Scenario.txt"], b"oem-tm2424")
            self.assertNotIn("OemVfs.cs", files)
            settings.vfs_probe = True
            lab.configure_guest(settings)
            with self.assertRaisesRegex(RuntimeError, "Incomplete VFS"):
                lab.run_checks(settings, self.base / "diag-vfs")
            lab.configure_guest(settings)
            signed = "HF ok same signed Xiaomi dokan2.dll 2.1.0.1000"
            installed = [
                "HF ok VFS control guest", "HF ok VFS running before probe", signed,
                "HF VFS installed api=210 driver=400 device=True mounts=null/0",
                "HF VFS installed create=0", "HF VFS installed mounted=list/1",
                "HF VFS installed enumerated=1", "HF VFS installed read=HF01",
                "HF VFS installed write-readback=HF02 callbacks=1/2/1",
                "HF VFS installed released=null/0", "HF VFS complete installed",
            ]
            removed = [
                "HF ok VFS control guest", "HF ok VFS absent before control", signed,
                "HF VFS removed api=210 driver=0 device=False mounts=null/0",
                "HF VFS removed create=-3", "HF VFS complete removed",
            ]
            full = trace[:2] + installed + trace[2:5] + removed + trace[5:]
            overlay.return_value = "\n".join(full)
            lab.run_checks(settings, self.base / "diag-vfs")
            self.assertIn("OemVfs.cs", overlay.call_args.args[3])
            for i in range(1, len(full) - 2):
                with self.assertRaises(RuntimeError):
                    lab.check_vfs("\n".join(full[:i] + full[i+1:]))
            for valid, bad in (("installed create=0", "installed create=-3"),
                               ("removed create=-3", "removed create=0"),
                               ("removed create=-3", "removed create=-5"),
                               ("driver=400", "driver=0"), ("HF02", "HF01"),
                               ("HF02 callbacks=1/2/1", "HF02"),
                               ("callbacks=1/2/1", "callbacks=1/2"),
                               ("callbacks=1/2/1", "callbacks=1/2/1/1"),
                               ("callbacks=1/2/1", "callbacks=1/2/0"),
                               ("HF VFS complete installed", "HF VFS installed io-failed=5\nHF VFS complete installed"),
                               ("HF VFS complete removed", "HF VFS complete removed\nHF VFS complete removed")):
                with self.assertRaises(RuntimeError):
                    lab.check_vfs(overlay.return_value.replace(valid, bad))
            with self.assertRaises(RuntimeError):
                lab.check_vfs("\n".join(trace[:2] + removed + trace[2:5] + installed + trace[5:]))
            for i in range(len(trace)):
                with self.assertRaises(RuntimeError):
                    lab.check_result("\n".join(trace[:i] + trace[i+1:]), settings.scenario, "6.0.2.47",
                                     "26100", True, False)

    def test_device_vfs_needs_a_device_guest_and_both_controls(self):
        settings = guest("11", "device-vfs")
        self.assertEqual(settings.base_key, "11-device")
        self.write_base(json.dumps(lab.base_record(settings)), settings.ready)
        settings.base = settings.packages = self.base
        settings.version, settings.tier = "0.6.7-rc.8", "primary"
        settings.installer, settings.accept_xiaomi_terms = "original.exe", True
        settings.discard, settings.redist = False, None
        target = self.base / "diag-device-vfs"
        signed = "HF ok same signed Xiaomi dokan2.dll 2.1.0.1000"
        trace = [
            "HF VFS baseline clean", signed, "HF VFS baseline api=210 driver=0 device=False mounts=null/0",
            "HF VFS baseline create=-3", "HF VFS complete baseline", "HF VFS only driver added", signed,
            "HF VFS installed api=210 driver=400 device=True mounts=null/0", "HF VFS installed create=0",
            "HF VFS installed mounted=list/1", "HF VFS installed enumerated=1", "HF VFS installed read=HF01",
            "HF VFS installed write-readback=HF02 callbacks=1/2/1", "HF VFS installed released=null/0",
            "HF VFS complete installed", "HF VFS only driver deleted", "HF reboot before checking VFS removal",
            "HF ok VFS removal checkpoint",
            "HF VFS registration absent image retained", signed, "HF VFS removed api=210 driver=0 device=False mounts=null/0",
            "HF VFS removed create=-3", "HF VFS complete removed",
            "HF DIAGNOSTIC PASS device-vfs 0.6.7-rc.8 26100",
        ]
        with (patch.object(lab, "run_overlay", return_value="\n".join(trace)) as overlay,
              patch.object(lab, "write_receipt") as receipt,
              patch.object(lab.subprocess, "check_output", return_value="a" * 40)):
            for key, bad in (("version", "0.6.7"), ("tier", "compatible"), ("base_key", "11-oem"),
                             ("installer", None), ("accept_xiaomi_terms", False)):
                with patch.object(settings, key, bad), self.assertRaises(ValueError):
                    lab.run_checks(settings, target)
            with self.assertRaises(ValueError):
                lab.run_checks(settings, self.base / "formal")
            overlay.assert_not_called()
            lab.run_checks(settings, target)
            files = overlay.call_args.args[3]
            self.assertIn("OemVfs.cs", files)
            self.assertIn("DeviceVfs.ps1", files)
            receipt.assert_not_called()
            for i in range(len(trace)):
                overlay.return_value = "\n".join(trace[:i] + trace[i+1:])
                with self.assertRaises(RuntimeError):
                    lab.run_checks(settings, target)
            overlay.return_value = "\n".join(trace).replace("removed create=-3", "removed create=0")
            with self.assertRaises(RuntimeError):
                lab.run_checks(settings, target)
            cli = [*trace[:5], "HF ok VFS CLI install", "HF ok VFS installed readback", "HF VFS CLI installed",
                   *trace[6:10], "HF VFS protected mount", *trace[10:15], "HF ok VFS pending removal 3010",
                   "HF ok VFS pending status", "HF VFS detached after base services", *trace[16:-1],
                   "HF VFS reinstalled", "HF reboot before checking VFS MSI removal", "HF VFS MSI registration removed"]
            external = [*trace[:5], "HF VFS external image protected", "HF VFS external service protected",
                        "HF reboot before checking VFS MSI removal", "HF VFS external registration retained"]
            restart = ["HF VFS deployment previous", "HF VFS deployment upgraded", *cli[:8],
                       "HF reboot before checking registered VFS", "HF ok VFS registered checkpoint",
                       "HF VFS deployment restarted", "HF VFS registered status=installed", *trace[6:15], *cli[-2:]]
            settings.previous = "stable.msi"
            for scenario, stages in (("device-vfs-cli", cli), ("device-vfs-external", external),
                                     ("device-vfs-restart", restart)):
                settings.scenario = scenario
                lab.configure_guest(settings)
                self.assertEqual(settings.base_key, "11-device")
                overlay.return_value = "\n".join(stages + [f"HF DIAGNOSTIC PASS {scenario} 0.6.7-rc.8 26100"])
                lab.run_checks(settings, target)
                if scenario == "device-vfs-restart":
                    self.assertEqual(overlay.call_args.args[3]["Previous.msi"], Path(settings.previous))
                    with self.assertRaises(RuntimeError):
                        lab.check_vfs(overlay.return_value.replace("status=installed", "status=external"), scenario)
                for i in range(len(stages)):
                    with self.assertRaises(RuntimeError):
                        lab.check_vfs("\n".join(stages[:i] + stages[i+1:]), scenario)
            receipt.assert_not_called()
        for scenario, stages in (("device-vfs-cli", cli), ("device-vfs-external", external)):
            settings.scenario = scenario
            self.assert_candidate_control(settings, stages)

    def test_managed_upgrade_diagnostic_stays_separate(self):
        settings = guest("11", "managed-upgrade")
        self.assertEqual(settings.base_key, "11")
        self.write_base("26100", "HF BASE READY 26100")
        settings.base = settings.packages = self.base
        settings.version, settings.tier = "0.6.4", "primary"
        settings.previous, settings.installer, settings.redist = "stable.msi", "original.exe", "vc.exe"
        settings.img, settings.discard = "qemu-img", False
        manifest = {"sourceCommit": "product", "sourceRunId": "123", "sourceAttempt": "1"}
        (self.base / "release-manifest.json").write_text(json.dumps(manifest))
        target = self.base / "diag-test"
        target.mkdir()
        with (patch.object(lab, "disc") as disc, patch.object(lab, "launch") as launch,
              patch.object(lab, "write_receipt") as receipt, patch.object(lab.subprocess, "run"),
              patch.object(lab.subprocess, "check_output", return_value="scripts")):
            launch.return_value = "HF DIAGNOSTIC PASS managed-upgrade 0.6.4 26100\n"
            lab.run_checks(settings, target)
            files = disc.call_args.args[2]
            self.assertEqual(files["Source.txt"], b"diagnostic scripts=scripts product=product run=123 attempt=1")
            self.assertEqual(files["Previous.msi"], Path(settings.previous))
            self.assertEqual(files["Candidate.msi"], self.base / "HyperFluent-0.6.4-win-x64.msi")
            self.assertEqual(files["Xiaomi.exe"], Path(settings.installer))
            self.assertEqual(files["VcRedist.exe"], Path(settings.redist))
            self.assertEqual(files["Runtime.txt"], b"6.0.2.47")
            self.assertIn("Deployment.ps1", files)
            self.assertNotIn("Offline.dll", files)
            launch.return_value = "HF PASS managed-upgrade 0.6.4 26100\n"
            with self.assertRaises(RuntimeError):
                lab.run_checks(settings, target)
            receipt.assert_not_called()
            for scenario in ("managed-upgrade", "takeover-upgrade"):
                settings.scenario = scenario
                lab.configure_guest(settings)
                self.assertEqual(settings.base_key, "11-oem" if scenario == "takeover-upgrade" else "11")
                self.write_base(json.dumps(lab.base_record(settings)), settings.ready)
                launch.return_value = f"HF PASS {scenario} 0.6.4 26100\n"
                formal = self.base / scenario
                formal.mkdir()
                lab.run_checks(settings, formal)
                files = disc.call_args.args[2]
                self.assertNotIn("Source.txt", files)
                self.assertNotIn("Offline.dll", files)
                self.assertEqual(files["Previous.msi"], Path(settings.previous))
                self.assertEqual(files["Xiaomi.exe"], Path(settings.installer))
                self.assertEqual(files["VcRedist.exe"], Path(settings.redist))
                receipt.assert_called_once()
                receipt.reset_mock()


if __name__ == "__main__":
    unittest.main()
