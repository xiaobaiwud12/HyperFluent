import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest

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


if __name__ == "__main__":
    unittest.main()
