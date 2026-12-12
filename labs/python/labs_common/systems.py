"""Thin HTTP clients for the seven fake systems, and the helper that makes sure they are running.

The application holds `X-Api-Key`. The model never sees it. Every call is recorded as
`{url, status, ms}` so a lab can print a request log and an audit file.
"""
from __future__ import annotations

import json
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from contextlib import AbstractContextManager, contextmanager, nullcontext
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any, Callable, Iterator

from .settings import Settings

TIMEOUT_S = 4  # spec section 4.9: lab clients give up after 4 seconds
SYSTEM_NAMES = {
    "ehr": "Electronic health record",
    "lis": "Laboratory system",
    "pharmacy": "Pharmacy system",
    "docs": "Document store",
    "knowledge": "Knowledge base",
    "translate": "Translation service",
    "consent": "Consent service",
}


@dataclass(frozen=True)
class HttpCall:
    """What the application did on the wire. `status` is 0 when no answer came back."""

    method: str
    url: str
    status: int
    ms: int
    system: str
    gate: bool = False  # True for the policy gate's own lookups (consent, care team, document owner)

    def as_audit(self) -> dict[str, Any]:
        return {"url": self.url, "status": self.status, "ms": self.ms}


@dataclass(frozen=True)
class Reply:
    call: HttpCall
    body: Any  # parsed JSON, or None when there was no usable answer
    error: str = ""  # plain-language failure for 5xx and timeouts

    @property
    def ok(self) -> bool:
        return 200 <= self.call.status < 300


class Systems:
    """Client for all seven systems. `spinner` and `on_call` let a lab show progress."""

    def __init__(
        self,
        settings: Settings,
        spinner: Callable[[str], AbstractContextManager[Any]] | None = None,
        on_call: Callable[[HttpCall], None] | None = None,
    ) -> None:
        self.base = settings.fake_url
        self._key = settings.fake_key
        self._spinner = spinner or (lambda _text: nullcontext())
        self._on_call = on_call
        self.calls: list[HttpCall] = []
        self._gate_depth = 0

    def get(self, path: str, **params: str | None) -> Reply:
        query = urllib.parse.urlencode({k: v for k, v in params.items() if v is not None})
        return self._send("GET", path + (f"?{query}" if query else ""), None)

    def post(self, path: str, body: dict[str, Any]) -> Reply:
        return self._send("POST", path, body)

    def _send(self, method: str, target: str, body: dict[str, Any] | None) -> Reply:
        data = json.dumps(body).encode() if body is not None else None
        request = urllib.request.Request(self.base + target, data=data, method=method)
        request.add_header("X-Api-Key", self._key)
        if data is not None:
            request.add_header("Content-Type", "application/json")
        started = time.perf_counter()
        status, payload, error = 0, None, ""
        with self._spinner(f"{method} {target} ..."):
            try:
                with urllib.request.urlopen(request, timeout=TIMEOUT_S) as response:
                    status, payload = response.status, json.load(response)
            except urllib.error.HTTPError as exc:
                status, payload = exc.code, _json_or_none(exc.read())
                error = f"HTTP {exc.code}"
            except (TimeoutError, urllib.error.URLError, OSError) as exc:
                error = "timeout" if "timed out" in str(exc) else "unreachable"
        call = HttpCall(method, self.base + target, status, round((time.perf_counter() - started) * 1000),
                        target.lstrip("/").split("/", 1)[0], self._gate_depth > 0)
        self.calls.append(call)
        if self._on_call:
            self._on_call(call)
        return Reply(call, payload, error)

    @contextmanager
    def gate_lookups(self) -> Iterator[None]:
        """Mark calls made inside as the policy gate's own, so the screen can tell them from data retrieval."""
        self._gate_depth += 1
        try:
            yield
        finally:
            self._gate_depth -= 1

    # --- admin routes, used by the labs to show the request log and to inject faults ---

    def admin(self, method: str, path: str, body: dict[str, Any] | None = None) -> Any:
        """Admin calls are not part of the audit trail and carry no key."""
        data = json.dumps(body).encode() if body is not None else None
        request = urllib.request.Request(self.base + path, data=data, method=method)
        request.add_header("Content-Type", "application/json")
        with urllib.request.urlopen(request, timeout=TIMEOUT_S) as response:
            return json.load(response)

    def request_log(self) -> list[dict[str, Any]]:
        return self.admin("GET", "/admin/requests?limit=50")["requests"]

    def audit_calls(self) -> list[dict[str, Any]]:
        return [asdict(c) for c in self.calls]


def _json_or_none(raw: bytes) -> Any:
    try:
        return json.loads(raw)
    except ValueError:
        return None


def is_running(url: str) -> bool:
    try:
        with urllib.request.urlopen(url.rstrip("/") + "/health", timeout=1) as response:
            return response.status == 200
    except OSError:
        return False


def ensure_fake_apis(settings: Settings) -> str:
    """Return `external` when a server already answers, otherwise start one in this process.

    The embedded server runs in a daemon thread, so it ends with the lab.
    """
    if is_running(settings.fake_url):
        return "external"
    sys.path.insert(0, str(Path(__file__).resolve().parent.parent))  # fake_health_apis.py sits beside the labs
    import fake_health_apis

    fake_health_apis.start_in_thread(url=settings.fake_url, quiet=True, api_key=settings.fake_key)
    return "embedded"
