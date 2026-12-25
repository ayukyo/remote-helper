"""Read-only update metadata checks shared by the Linux local API.

Only the fixed official GitHub API is requested. Release assets are never
downloaded or executed; opening a release is an explicit user action.
"""

from __future__ import annotations

import json
import re
import urllib.parse
import urllib.request
from typing import Any, Callable

from . import __version__

PROJECT_URL = "https://github.com/ayukyo/remote-helper"
LATEST_RELEASE_API = "https://api.github.com/repos/ayukyo/remote-helper/releases/latest"
RELEASE_TAG_BASE = PROJECT_URL + "/releases/tag/"
AVAILABLE = "available"
UP_TO_DATE = "up_to_date"
UNAVAILABLE = "unavailable"
MAX_RESPONSE_BYTES = 256 * 1024
_VERSION = re.compile(
    r"^[vV]?(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})"
    r"(?:-([0-9A-Za-z.-]+))?$",
    re.ASCII,
)


def fetch_latest_release() -> str:
    """Return a bounded, UTF-8 latest-release document from the fixed endpoint."""
    request = urllib.request.Request(LATEST_RELEASE_API, headers={
        "User-Agent": "RemoteHelper/" + __version__,
        "Accept": "application/vnd.github+json",
        "X-GitHub-Api-Version": "2022-11-28",
    }, method="GET")
    with urllib.request.urlopen(request, timeout=8) as response:
        payload = response.read(MAX_RESPONSE_BYTES + 1)
    if len(payload) > MAX_RESPONSE_BYTES:
        raise ValueError("Release metadata is too large.")
    return payload.decode("utf-8", errors="strict")


def _parse_version(value: str) -> tuple[tuple[int, int, int], str | None, str] | None:
    if not isinstance(value, str) or not value or len(value) > 128:
        return None
    match = _VERSION.fullmatch(value)
    if not match:
        return None
    major, minor, patch = (int(match.group(i)) for i in (1, 2, 3))
    pre = match.group(4)
    if pre is not None:
        for identifier in pre.split("."):
            if not identifier:
                return None
            if identifier.isdigit():
                if (len(identifier) > 1 and identifier[0] == "0") or int(identifier) > 2147483647:
                    return None
    display = f"{major}.{minor}.{patch}" + ("-" + pre if pre else "")
    return (major, minor, patch), pre, display


def _precedence(left: tuple[tuple[int, int, int], str | None, str],
                right: tuple[tuple[int, int, int], str | None, str]) -> int:
    if left[0] != right[0]:
        return 1 if left[0] > right[0] else -1
    left_pre, right_pre = left[1], right[1]
    if left_pre is None:
        return 0 if right_pre is None else 1
    if right_pre is None:
        return -1
    for a, b in zip(left_pre.split("."), right_pre.split(".")):
        a_num, b_num = a.isdigit(), b.isdigit()
        if a_num and b_num:
            if int(a) != int(b):
                return 1 if int(a) > int(b) else -1
        elif a_num != b_num:
            return -1 if a_num else 1
        elif a != b:
            return 1 if a > b else -1
    left_parts, right_parts = left_pre.split("."), right_pre.split(".")
    return (len(left_parts) > len(right_parts)) - (len(left_parts) < len(right_parts))


def _unavailable(current: str) -> dict[str, Any]:
    parsed = _parse_version(current)
    return {"status": UNAVAILABLE, "currentVersion": parsed[2] if parsed else str(current).strip(),
            "latestVersion": None, "releaseUrl": None}


def evaluate_release(payload: str, current: str = __version__) -> dict[str, Any]:
    """Never trust arbitrary renderer input or a release URL from the API body."""
    parsed_current = _parse_version(current)
    if parsed_current is None:
        return _unavailable(current)
    try:
        document = json.loads(payload)
        if not isinstance(document, dict):
            return _unavailable(current)
        for flag in ("draft", "prerelease"):
            if flag in document and not isinstance(document[flag], bool):
                return _unavailable(current)
            if document.get(flag) is True:
                return _unavailable(current)
        tag = document.get("tag_name")
        if not isinstance(tag, str) or not tag or len(tag) > 128 or tag != tag.strip():
            return _unavailable(current)
        latest = _parse_version(tag)
        if latest is None:
            return _unavailable(current)
        if _precedence(latest, parsed_current) > 0:
            return {"status": AVAILABLE, "currentVersion": parsed_current[2],
                    "latestVersion": latest[2],
                    "releaseUrl": RELEASE_TAG_BASE + urllib.parse.quote(tag, safe="")}
        return {"status": UP_TO_DATE, "currentVersion": parsed_current[2],
                "latestVersion": latest[2], "releaseUrl": None}
    except (ValueError, TypeError, RecursionError):
        return _unavailable(current)
