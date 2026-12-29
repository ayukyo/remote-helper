from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper.backend import Backend
from remote_helper.provisioner import ProvisionFailure
from remote_helper.provisioning import build_report, unsupported_report
from remote_helper.vault import SecretVault


BASE = {
    "os_family": "ubuntu", "os_version": "22.04", "desktop": "gnome", "desktop_checked": "1",
    "installed": "1", "grdctl": "1", "tls_configured": "1", "service_enabled": "1",
    "service_active": "1", "rdp_port": "1", "jetson": "0", "thor": "0",
}


def chosen(report):
    return [a["id"] for a in report["actions"] if a["selected"]]


class ProvisioningPolicyTests(unittest.TestCase):
    def test_missing_package_plans_only_install_and_required_settings(self):
        r = build_report(dict(BASE, installed="0", grdctl="0", tls_configured="0",
                              service_enabled="0", service_active="0", rdp_port="0"), False)
        self.assertTrue(r["canPrepare"])
        self.assertFalse(r["remoteReady"])
        self.assertFalse(r["ready"])
        self.assertEqual(len(r["capabilities"]), 10)
        self.assertEqual(len(r["actions"]), 6)
        self.assertEqual(chosen(r), ["install", "configure", "credentials", "start"])
        self.assertEqual(r["warnings"], [])

    def test_open_port_alone_is_not_ready(self):
        r = build_report(dict(BASE, tls_configured="0"), True)
        self.assertFalse(r["remoteReady"])
        self.assertFalse(r["ready"])
        self.assertTrue(r["canPrepare"])
        self.assertIn("configure", chosen(r))

    def test_remote_ready_requires_local_port_proof(self):
        ready = build_report(dict(BASE), True)
        self.assertTrue(ready["remoteReady"] and ready["ready"])
        self.assertFalse(ready["canPrepare"])
        self.assertEqual(chosen(ready), [])
        self.assertIn("本机 3389 端口可达", ready["summary"])

        unknown = build_report(dict(BASE), None)
        self.assertTrue(unknown["remoteReady"])
        self.assertFalse(unknown["ready"])
        self.assertFalse(unknown["canPrepare"])
        self.assertIn("尚需确认本机到 3389", unknown["summary"])

        blocked = build_report(dict(BASE), False)
        self.assertTrue(blocked["remoteReady"])
        self.assertFalse(blocked["ready"])
        self.assertFalse(blocked["canPrepare"])
        self.assertIn("本机无法连接", blocked["summary"])
        self.assertTrue(blocked["warnings"])

    def test_unknown_remote_capability_is_a_blocker(self):
        r = build_report(dict(BASE, service_active=""), False)
        self.assertFalse(r["canPrepare"])
        self.assertEqual(chosen(r), [])
        self.assertTrue(any("无法读取的远程桌面能力" in w for w in r["warnings"]))

    def test_installed_package_with_missing_grdctl_is_not_reinstalled(self):
        r = build_report(dict(BASE, installed="1", grdctl="0", tls_configured="0"), False)
        self.assertFalse(r["canPrepare"])
        self.assertEqual(chosen(r), [])
        self.assertTrue(any("缺少 grdctl" in w for w in r["warnings"]))

    def test_unknown_grdctl_is_not_misreported_as_missing(self):
        r = build_report(dict(BASE, grdctl=""), False)
        self.assertFalse(r["canPrepare"])
        self.assertEqual(chosen(r), [])
        self.assertTrue(any("无法读取的远程桌面能力" in w for w in r["warnings"]))
        self.assertFalse(any("缺少 grdctl" in w for w in r["warnings"]))

    def test_gnome42_unknown_display_and_keyring_stop_without_switching_profile(self):
        found = dict(BASE, jetson="1", thor="0", grd_major="42", xorg_running="1",
                     monitor_count="0", xorg_state="custom", monitors_xml="absent",
                     keyring_locked="", unlock_present="0")
        r = build_report(found, False)
        self.assertFalse(r["canPrepare"])
        self.assertEqual(chosen(r), [])
        self.assertTrue(any("已知基线" in w for w in r["warnings"]))
        self.assertTrue(any("密钥环状态" in w for w in r["warnings"]))
        desc = {a["id"]: a["reason"] for a in r["actions"]}
        self.assertIn("不会执行", desc["display"])

    def test_unchanged_remote_does_not_select_display_or_keyring(self):
        found = dict(BASE, jetson="1", thor="0", grd_major="42", xorg_running="1",
                     monitor_count="1", keyring_locked="0", unlock_present="1")
        r = build_report(found, True)
        self.assertTrue(r["ready"])
        self.assertEqual(chosen(r), [])
        desc = {a["id"]: a["reason"] for a in r["actions"]}
        self.assertIn("无需配置", desc["display"])
        self.assertIn("已解锁", desc["keyring"])

    def test_physical_display_restores_only_known_managed_baseline(self):
        def display(physical, xorg, monitors, count):
            return dict(BASE, jetson="1", thor="0", grd_major="42", xorg_running="1",
                        monitor_count=count, keyring_locked="0", unlock_present="1",
                        physical_display=physical, xorg_state=xorg, monitors_xml=monitors)

        # 即使受管虚拟输出依然出现在 RandR 中，实体接入后也应自动还原本工具写入的配置。
        restore = build_report(display("1", "managed", "managed", "1"), True)
        self.assertTrue(restore["canPrepare"] and not restore["remoteReady"])
        self.assertEqual(chosen(restore), ["display", "configure", "credentials", "start"])
        capability = {c["id"]: c for c in restore["capabilities"]}["display"]
        self.assertEqual(capability["status"], "missing")
        self.assertIn("检测到物理显示器接入", capability["detail"])
        reason = {a["id"]: a["reason"] for a in restore["actions"]}["display"]
        self.assertIn("原厂显示配置", reason)

        virtual_only = build_report(display("0", "managed", "managed", "1"), True)
        self.assertTrue(virtual_only["ready"] and chosen(virtual_only) == [])
        stock = build_report(display("1", "stock", "absent", "1"), True)
        self.assertTrue(stock["ready"] and chosen(stock) == [])
        for xorg, monitors in (("stock", "managed"), ("managed", "absent")):
            with self.subTest(xorg=xorg, monitors=monitors):
                stale = build_report(display("1", xorg, monitors, "1"), True)
                self.assertTrue(stale["canPrepare"])
                self.assertEqual(chosen(stale), ["display", "configure", "credentials", "start"])

        no_output = build_report(display("1", "stock", "absent", "0"), True)
        self.assertFalse(no_output["canPrepare"] and no_output["remoteReady"])
        self.assertEqual(chosen(no_output), [])
        self.assertEqual({c["id"]: c for c in no_output["capabilities"]}["display"]["status"], "blocked")
        self.assertTrue(any("物理显示器接入" in w for w in no_output["warnings"]))

        for xorg, monitors in (("other", "managed"), ("managed", "other")):
            with self.subTest(xorg=xorg, monitors=monitors):
                unknown = build_report(display("1", xorg, monitors, "1"), True)
                self.assertFalse(unknown["canPrepare"] or unknown["remoteReady"])
                self.assertEqual(chosen(unknown), [])
                self.assertEqual({c["id"]: c for c in unknown["capabilities"]}["display"]["status"], "blocked")

        # 旧设备检测没有该字段时保持既有决策，不改变普通 GNOME 或无屏路径。
        linear = build_report(display("unknown", "managed", "managed", "1"), True)
        self.assertTrue(linear["ready"] and chosen(linear) == [])

    def test_supported_false_and_desktop_unconfirmed_keep_fixed_shape(self):
        for found in (dict(BASE, os_version="20.04"), dict(BASE, desktop_checked="0")):
            with self.subTest(found=found):
                r = build_report(found, False, found.get("desktop_checked") == "1")
                self.assertFalse(r["supported"])
                self.assertFalse(r["canPrepare"])
                self.assertEqual(chosen(r), [])
                self.assertEqual((len(r["capabilities"]), len(r["actions"])), (10, 6))

        blocked = unsupported_report("当前系统不受支持。")
        self.assertEqual(blocked["summary"], "当前系统不受支持。")
        self.assertEqual(blocked["warnings"], ["当前系统不受支持。"])
        self.assertFalse(blocked["canPrepare"])
        self.assertEqual((len(blocked["capabilities"]), len(blocked["actions"])), (10, 6))
        self.assertEqual([c["id"] for c in blocked["capabilities"] if c["status"] == "ok"], [])
        self.assertTrue(all(not a["selected"] for a in blocked["actions"]))


class InspectBackendTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.vault = SecretVault(Path(self.tmp.name), "file")
        self.backend = Backend(self.tmp.name, vault=self.vault, provisioner=False)
        self.backend.set_token("test-token")
        self.calls = []
        self.next_host = 1
        self.result = build_report(dict(BASE), True)

        def diagnose(*args):
            self.calls.append(args)
            return self.result

        self.backend.provisioner = SimpleNamespace(diagnose=diagnose)

    def request(self, method, target, body=None):
        response = self.backend.handle(method, target, "test-token", None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def create(self, **values):
        payload = {"alias": "board", "host": f"192.0.2.{self.next_host}", "port": 3389,
                   "username": "orbbec", "password": "s3cret", "autoPrepare": False}
        self.next_host += 1
        payload.update(values)
        status, result = self.request("POST", "/api/records", payload)
        self.assertEqual(status, 201, result)
        return result["record"]

    def test_inspect_returns_report_without_changing_connection(self):
        record = self.create()
        before = self.backend.records_path.read_bytes()
        status, data = self.request("POST", f"/api/records/{record['id']}/inspect")
        self.assertEqual(status, 200, data)
        self.assertTrue(data["ok"])
        self.assertEqual(data["report"], self.result)
        self.assertEqual(self.calls, [(record["host"], 3389, "orbbec", "s3cret")])
        self.assertEqual(self.backend.records_path.read_bytes(), before)
        log = self.backend.log_path.read_text(encoding="utf-8")
        self.assertIn("INSPECT ok", log)
        self.assertNotIn("s3cret", log)
        self.assertNotIn("s3cret", self.backend.handle("GET", f"/api/records/{record['id']}", "test-token", None).body)

    def test_inspect_validates_kind_port_username_password_before_ssh(self):
        cases = [
            ({"port": 3390}, "UNSUPPORTED_RDP_PORT"),
            ({"username": ""}, "MISSING_USERNAME"),
            ({"password": ""}, "MISSING_PASSWORD"),
        ]
        for changes, code in cases:
            with self.subTest(code=code):
                record = self.create(**changes)
                status, data = self.request("POST", f"/api/records/{record['id']}/inspect")
                self.assertEqual((status, data["error"]["code"]), (409, code))
                self.assertEqual(self.calls, [])

        record = self.create()
        self.backend._state["records"][-1]["kind"] = "adb-vnc"
        status, data = self.request("POST", f"/api/records/{record['id']}/inspect")
        self.assertEqual((status, data["error"]["code"]), (409, "INSPECT_UNSUPPORTED"))
        self.assertEqual(self.calls, [])

    def test_missing_diagnose_capability_is_explicit(self):
        record = self.create()
        self.backend.provisioner = None
        status, data = self.request("POST", f"/api/records/{record['id']}/inspect")
        self.assertEqual((status, data["error"]["code"]), (409, "INSPECT_UNSUPPORTED"))

    def test_remote_failures_are_mapped_without_leaking_password(self):
        record = self.create()
        path = f"/api/records/{record['id']}/inspect"
        for code, expected in (("SSH_AUTH_FAILED", 502), ("SSH_HOST_KEY_CHANGED", 502), ("PREPARE_FAILED", 409)):
            with self.subTest(code=code):
                def fail(*_args):
                    raise ProvisionFailure(code, "体检失败，未修改设备。")
                self.backend.provisioner = SimpleNamespace(diagnose=fail)
                status, data = self.request("POST", path)
                self.assertEqual((status, data["error"]["code"]), (expected, code))
                self.assertNotIn("s3cret", json.dumps(data))
                self.assertNotIn("s3cret", self.backend.log_path.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main(verbosity=2)
