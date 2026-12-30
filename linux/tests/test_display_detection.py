import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
WINDOWS_SOURCE = ROOT.parent / "src" / "RemoteHelper" / "RemoteProvisioning.cs"
LINUX_SOURCE = ROOT / "remote_helper" / "scripts" / "detect.sh"


class DisplayDetectionTests(unittest.TestCase):
    @staticmethod
    def _block(path):
        source = path.read_text(encoding="utf-8")
        start = source.index("raw_display=0")
        end = source.index("keyring_locked=-1", start)
        return source[start:end].replace("/sys/class/drm/", "${drm}/")

    def test_windows_and_linux_detectors_reject_stale_connector_after_unplug(self):
        shell = shutil.which("dash") or shutil.which("sh")
        self.assertIsNotNone(shell)
        blocks = [
            ("Windows 内嵌检测", self._block(WINDOWS_SOURCE)),
            ("Linux 脚本检测", self._block(LINUX_SOURCE)),
        ]
        self.assertEqual(blocks[0][1], blocks[1][1])

        scenarios = [
            ("stock_unplugged_despite_stale_driver", True, "stock", "absent", 0, 0, "0", "", 1),
            ("stock_active_output", True, "stock", "absent", 1, 0, "1", "Screen 0: minimum 8 x 8\nDP-0 disconnected primary (normal)\nHDMI-0 connected primary 1920x1080+0+0 (normal)\n", 1),
            ("managed_xorg_keeps_raw_for_restore", True, "managed", "managed", 0, 0, "1", "HDMI-0 disconnected (normal)\n", 0),
            ("managed_layout_keeps_raw_for_restore", True, "stock", "managed", 0, 0, "1", "HDMI-0 disconnected (normal)\n", 0),
            ("writeback_only_is_not_physical", False, "stock", "absent", 1, 0, "0", "HDMI-0 connected primary 1920x1080+0+0 (normal)\n", 0),
            ("randr_failure_falls_back_to_raw", True, "stock", "absent", 1, 1, "1", "", 1),
        ]
        for label, snippet in blocks:
            for name, hdmi_raw, xorg, monitors, count, randr_rc, expected, randr, calls in scenarios:
                with self.subTest(detector=label, scenario=name), tempfile.TemporaryDirectory() as tmp:
                    temp = Path(tmp)
                    drm = temp / "drm"
                    raw_status = "connected" if hdmi_raw else "disconnected"
                    (drm / "card0-HDMI-1").mkdir(parents=True)
                    (drm / "card0-HDMI-1" / "status").write_text(raw_status + "\n", encoding="ascii")
                    (drm / "card0-Writeback-1").mkdir()
                    (drm / "card0-Writeback-1" / "status").write_text("connected\n", encoding="ascii")

                    bin_dir = temp / "bin"
                    bin_dir.mkdir()
                    shim = bin_dir / "xrandr"
                    output = temp / "randr.out"
                    output.write_text(randr, encoding="ascii")
                    shim.write_text("\n".join([
                        "#!/bin/sh",
                        'printf "called\\n" >> "$FAKE_XRANDR_CALLS"',
                        'cat "$FAKE_RANDR_FILE"',
                        'exit "$FAKE_RANDR_RC"',
                        "",
                    ]), encoding="ascii")
                    shim.chmod(0o755)
                    calls_file = temp / "calls"
                    prelude = "\n".join([
                        "set -u",
                        "runtime=/nonexistent",
                        "xorg_state=" + xorg,
                        "monitors_xml=" + monitors,
                        "monitor_count=" + str(count),
                        "",
                    ])
                    script = prelude + snippet + '\necho "RESULT physical_display=$physical_display"\n'
                    env = dict(os.environ, PATH=str(bin_dir) + os.pathsep + os.environ["PATH"], drm=str(drm),
                               FAKE_RANDR_FILE=str(output), FAKE_RANDR_RC=str(randr_rc), FAKE_XRANDR_CALLS=str(calls_file))
                    result = subprocess.run([shell, "-c", script], env=env, text=True, capture_output=True, timeout=10)
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertIn("RESULT physical_display=" + expected, result.stdout, result.stderr)
                    actual_calls = len(calls_file.read_text().splitlines()) if calls_file.exists() else 0
                    self.assertEqual(actual_calls, calls, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
