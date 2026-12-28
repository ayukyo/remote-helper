from __future__ import annotations

import base64
import importlib.util
import re
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]


def _load(name: str):
    spec = importlib.util.spec_from_file_location(name, ROOT / "scripts" / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(module)
    return module


class ScriptBoundaryTests(unittest.TestCase):
    def test_generated_windows_payload_decodes_without_source_line_endings(self):
        cases = [
            ("generate_device_info_probe", "DeviceInfoProbe.g.cs", b"#!/bin/sh\necho ok\n"),
            ("generate_rdp_wake_script", "RdpWakeScript.g.cs", b"#!/usr/bin/env python3\necho ok\n"),
        ]
        for generator_name, output_name, lf in cases:
            with self.subTest(generator=generator_name):
                generator = _load(generator_name)
                expected_csharp, expected_python = generator.render()
                self.assertEqual((ROOT / "src" / "RemoteHelper" / output_name).read_text(encoding="utf-8"), expected_csharp)
                generated_python = ROOT / "linux" / "remote_helper" / (
                    "device_info_probe.py" if "device_info" in generator_name else "rdp_wake_script.py"
                )
                self.assertEqual(generated_python.read_text(encoding="utf-8"), expected_python)
                self.assertEqual(expected_csharp, expected_csharp.encode("ascii").decode("ascii"))
                self.assertNotIn('Script = """', expected_csharp)
                payload = "".join(re.findall(r'^\s+"([A-Za-z0-9+/=]+)"', expected_csharp, re.MULTILINE))
                decoded = base64.b64decode(payload, validate=True)
                self.assertNotIn(b"\r", decoded)
                self.assertTrue(decoded.endswith(b"\n"))
                with tempfile.TemporaryDirectory() as temp:
                    source = Path(temp) / "source"
                    with mock.patch.object(generator, "SOURCE", source):
                        source.write_bytes(decoded)
                        lf_result = generator.render()
                        self.assertEqual(lf_result, (expected_csharp, expected_python))
                        source.write_bytes(decoded.replace(b"\n", b"\r\n"))
                        self.assertEqual(generator.render(), lf_result)

    def test_generators_refuse_nul_and_raw_triple_quotes(self):
        cases = [
            ("generate_device_info_probe", b"#!/bin/sh\necho ok\x00\n"),
            ("generate_device_info_probe", b'#!/bin/sh\necho """\n'),
            ("generate_rdp_wake_script", b"print('ok')\x00\n"),
            ("generate_rdp_wake_script", b'print(""")\n'),
        ]
        for generator_name, content in cases:
            with self.subTest(generator=generator_name, content=content):
                generator = _load(generator_name)
                with tempfile.TemporaryDirectory() as temp:
                    source = Path(temp) / "source"
                    source.write_bytes(content)
                    with mock.patch.object(generator, "SOURCE", source):
                        with self.assertRaises(ValueError):
                            generator.render()


if __name__ == "__main__":
    unittest.main()
