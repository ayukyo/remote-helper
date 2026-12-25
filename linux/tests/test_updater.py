from __future__ import annotations

import json
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper import __version__, updater
from remote_helper.backend import Backend
from remote_helper.vault import SecretVault


def tag(value):
    return json.dumps({"tag_name": value})


class ReleaseMetadataTests(unittest.TestCase):
    def test_semver_order_and_normalization(self):
        stable = updater.evaluate_release(tag("v1.11.0"), "1.10.0")
        self.assertEqual(stable, {"status": "available", "currentVersion": "1.10.0", "latestVersion": "1.11.0",
                                  "releaseUrl": updater.RELEASE_TAG_BASE + "v1.11.0"})
        cases = [
            ("1.10.1", "1.10.0", "available"), ("1.9.9", "1.10.0", "up_to_date"),
            ("V1.10.0", "v1.10.0", "up_to_date"), ("1.2.0", "1.10.0", "up_to_date"),
            ("1.10.0", "1.9.99", "available"), ("99.0.0", "1.10.0", "available"),
            ("1.10.0-rc.1", "1.10.0", "up_to_date"), ("1.10.0", "1.10.0-rc.1", "available"),
            ("1.11.0-beta.10", "1.11.0-beta.2", "available"), ("1.11.0-beta.2", "1.11.0-beta.10", "up_to_date"),
            ("1.11.0-rc.1", "1.11.0-beta.9", "available"), ("1.11.0-alpha.1", "1.11.0-alpha", "available"),
            ("1.11.0-alpha.beta", "1.11.0-alpha.1", "available"), ("1.11.0-2", "1.11.0-10", "up_to_date"),
        ]
        for latest, current, expected in cases:
            with self.subTest(latest=latest, current=current):
                self.assertEqual(updater.evaluate_release(tag(latest), current)["status"], expected)

    def test_rejects_malformed_suspicious_or_prerelease_metadata(self):
        rejected = [
            '{"tag_name":"v99.0.0","draft":true}', '{"tag_name":"v99.0.0","prerelease":true}',
            '{"tag_name":"v99.0.0","prerelease":"true"}', "[]", "{}", '{"tag_name":null}',
            '{"tag_name":" v99.0.0"}', '{"tag_name":"v99.0.0?x=1"}', '{"tag_name":"v99.0.0#download"}',
            '{"tag_name":"v99.0.0/extra"}', '{"tag_name":"v99.0.0\\n"}', '{"tag_name":"v99.0.0.1"}',
            '{"tag_name":"99.0.0-01"}', '{"tag_name":"99.0.0-alpha..1"}',
            '{"tag_name":"99.0.0-alpha.2147483648"}', '{"tag_name":"99.0.0-\\u0661"}',
            "not json", "", "[", "NaN", '{"tag_name":"v99.0.0"}\\x00',
        ]
        for payload in rejected:
            with self.subTest(payload=payload):
                info = updater.evaluate_release(payload, "1.10.0")
                self.assertEqual(info["status"], "unavailable")
                self.assertIsNone(info["latestVersion"])
                self.assertIsNone(info["releaseUrl"])
        self.assertEqual(updater.evaluate_release(tag("v99.0.0"), "not-a-version")["status"], "unavailable")
        self.assertEqual(updater.evaluate_release(None, "1.10.0")["status"], "unavailable")  # type: ignore[arg-type]
        evil = json.dumps({"tag_name": "v99.0.0", "html_url": "https://evil.invalid/release",
                           "assets": [{"browser_download_url": "https://evil.invalid/a.exe"}]})
        self.assertEqual(updater.evaluate_release(evil, "1.10.0")["releaseUrl"],
                         updater.RELEASE_TAG_BASE + "v99.0.0")

    def test_fetch_is_bounded_metadata_only_get(self):
        payload = tag("v99.0.0").encode("utf-8")

        class Response:
            def __init__(self, value):
                self.value = value
                self.read_sizes = []

            def read(self, size):
                self.read_sizes.append(size)
                return self.value[:size]

            def __enter__(self):
                return self

            def __exit__(self, *_args):
                return False

        response = Response(payload)
        with mock.patch.object(updater.urllib.request, "urlopen", return_value=response) as opened:
            self.assertEqual(updater.fetch_latest_release(), payload.decode("utf-8"))
        request = opened.call_args.args[0]
        self.assertEqual(request.full_url, "https://api.github.com/repos/ayukyo/remote-helper/releases/latest")
        self.assertEqual(request.get_method(), "GET")
        self.assertEqual(request.get_header("User-agent"), "RemoteHelper/" + __version__)
        self.assertEqual(request.get_header("Accept"), "application/vnd.github+json")
        self.assertEqual(request.get_header("X-github-api-version"), "2022-11-28")
        self.assertIsNone(request.get_header("Authorization"))
        self.assertEqual(opened.call_args.kwargs, {"timeout": 8})
        self.assertEqual(response.read_sizes, [updater.MAX_RESPONSE_BYTES + 1])

        too_large = Response(b"x" * (updater.MAX_RESPONSE_BYTES + 1))
        with mock.patch.object(updater.urllib.request, "urlopen", return_value=too_large):
            with self.assertRaisesRegex(ValueError, "too large"):
                updater.fetch_latest_release()
        with mock.patch.object(updater.urllib.request, "urlopen", return_value=Response(b"\xff")):
            with self.assertRaises(UnicodeDecodeError):
                updater.fetch_latest_release()


class UpdaterBackendTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.vault = SecretVault(Path(self.tmp.name), "file")
        self.launcher = mock.Mock()
        self.opened = []
        self.feed = lambda: tag("v99.4.0")
        self.backend = Backend(self.tmp.name, vault=self.vault, launcher=self.launcher, provisioner=False,
                               opener=self.opened.append, update_feed=self._feed)
        self.backend.set_token("test-token")

    def _feed(self):
        return self.feed()

    def request(self, method, target, body=None, token="test-token"):
        response = self.backend.handle(method, target, token, None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def test_auth_opt_in_open_and_fixed_url(self):
        calls = []
        self.feed = lambda: calls.append("checked") or tag("v99.4.0")
        status, _ = self.request("GET", "/api/update-check", token=None)
        self.assertEqual((status, calls), (401, []))
        status, data = self.request("POST", "/api/open-release", {})
        self.assertEqual((status, data["error"]["code"], self.opened), (409, "NO_UPDATE_AVAILABLE", []))
        status, _ = self.request("GET", "/api/open-release")
        self.assertEqual(status, 405)

        before = {p.relative_to(self.tmp.name) for p in Path(self.tmp.name).rglob("*")}
        status, info = self.request("GET", "/api/update-check")
        expected = "https://github.com/ayukyo/remote-helper/releases/tag/v99.4.0"
        self.assertEqual((status, info), (200, {"ok": True, "status": "available", "currentVersion": __version__,
                                                "latestVersion": "99.4.0", "releaseUrl": expected}))
        self.assertEqual((calls, self.opened), (["checked"], []))
        self.launcher.launch.assert_not_called()
        self.assertEqual(before, {p.relative_to(self.tmp.name) for p in Path(self.tmp.name).rglob("*")})
        self.assertFalse(any(p.suffix.lower() in {".exe", ".zip", ".gz"} for p in Path(self.tmp.name).rglob("*")))

        status, data = self.request("POST", "/api/open-release", {"url": "file:///etc/passwd", "download": True})
        self.assertEqual((status, data["url"], self.opened), (200, expected, [expected]))

    def test_opener_failure_can_retry_and_up_to_date_clears_entry(self):
        self.assertIs(self.request("GET", "/api/update-check")[0], 200)

        def boom(_url):
            raise OSError("xdg-open missing")

        self.backend.opener = boom
        status, data = self.request("POST", "/api/open-release", {})
        expected = "https://github.com/ayukyo/remote-helper/releases/tag/v99.4.0"
        self.assertEqual((status, data["error"]["code"]), (500, "OPEN_RELEASE_FAILED"))
        self.assertIn(expected, data["error"]["message"])
        self.backend.opener = self.opened.append
        self.assertEqual(self.request("POST", "/api/open-release")[0], 200)
        self.assertEqual(self.opened, [expected])

        self.feed = lambda: tag("v" + __version__)
        status, info = self.request("GET", "/api/update-check")
        self.assertEqual((status, info["status"], info["releaseUrl"]), (200, "up_to_date", None))
        status, data = self.request("POST", "/api/open-release", {})
        self.assertEqual((status, data["error"]["code"], self.opened), (409, "NO_UPDATE_AVAILABLE", [expected]))

    def test_network_errors_degrade_safely_and_never_open(self):
        def offline():
            raise OSError("offline")

        self.feed = offline
        status, info = self.request("GET", "/api/update-check")
        self.assertEqual((status, info["ok"], info["status"], info["currentVersion"], info["latestVersion"],
                          info["releaseUrl"]), (200, True, "unavailable", __version__, None, None))
        self.assertEqual(self.request("POST", "/api/open-release")[0], 409)
        self.assertEqual(self.opened, [])

    def test_slow_metadata_does_not_block_workbench(self):
        entered, release = threading.Event(), threading.Event()

        def feed():
            entered.set()
            if not release.wait(5):
                raise TimeoutError("test did not release metadata")
            return tag("v" + __version__)

        self.feed = feed
        result = []

        def check():
            result.append(self.request("GET", "/api/update-check"))

        worker = threading.Thread(target=check)
        worker.start()
        try:
            self.assertTrue(entered.wait(3))
            status, data = self.request("GET", "/api/bootstrap")
            self.assertEqual((status, data["ok"]), (200, True))
        finally:
            release.set()
            worker.join(5)
        self.assertFalse(worker.is_alive())
        self.assertEqual(result[0][0], 200)
        self.assertEqual(result[0][1]["status"], "up_to_date")
        self.assertEqual(self.opened, [])


if __name__ == "__main__":
    unittest.main()
