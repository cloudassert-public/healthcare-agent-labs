"""The policy gate: application code that decides, before any HTTP call, whether a proposed tool call runs.

The session is trusted and built by the lab. The model's output is never used to build it.
Seven checks run in order (spec section 6); the first failure stops the call. Every decision,
including refusals, is appended to an audit trail.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from datetime import datetime
from typing import Any, Callable

from .systems import Systems
from .tools import TOOLS, Envelope, document_patient, refusal, run_tool

ALL_SCOPES = tuple(spec.scope for spec in TOOLS.values())
DEMO_CLINICIAN = "clinician-demo-01"


@dataclass(frozen=True)
class Session:
    session_id: str
    patient: str
    purpose: str
    exposed_tools: tuple[str, ...]
    scopes: tuple[str, ...] = ALL_SCOPES
    clinician: str = DEMO_CLINICIAN
    read_only: bool = True
    max_calls: int = 8

    def as_audit(self) -> dict[str, Any]:
        return {"session_id": self.session_id, "clinician": self.clinician, "patient": self.patient,
                "purpose": self.purpose, "scopes": list(self.scopes), "exposed_tools": list(self.exposed_tools),
                "read_only": self.read_only, "max_calls": self.max_calls}


@dataclass(frozen=True)
class Check:
    check: str
    passed: bool
    detail: str

    def as_audit(self) -> dict[str, Any]:
        return {"check": self.check, "pass": self.passed, "detail": self.detail}


@dataclass
class AuditEntry:
    time: str
    tool: str
    arguments: dict[str, Any]
    decision: str  # allowed | denied | blocked
    checks: list[Check]
    http: dict[str, Any] | None = None
    status: str = ""  # envelope status, for the timeline

    def as_audit(self) -> dict[str, Any]:
        return {"time": self.time, "tool": self.tool, "arguments": self.arguments, "decision": self.decision,
                "checks": [c.as_audit() for c in self.checks], "http": self.http}


def validate_arguments(schema: dict[str, Any], arguments: Any) -> str | None:
    """A small JSON-schema subset: required, no extra properties, type, enum, pattern, maxLength.

    Returns None when valid, otherwise a plain-language reason.
    """
    if not isinstance(arguments, dict):
        return "arguments must be a JSON object"
    props = schema["properties"]
    if missing := [k for k in schema["required"] if k not in arguments]:
        return f"missing required: {', '.join(missing)}"
    if extra := [k for k in arguments if k not in props]:
        return f"unexpected properties: {', '.join(extra)}"
    for key, value in arguments.items():
        rule = props[key]
        if not isinstance(value, str):
            return f"{key} must be a string"
        if "enum" in rule and value not in rule["enum"]:
            return f"{key} must be one of {', '.join(rule['enum'])}"
        if "pattern" in rule and not re.search(rule["pattern"], value):
            return f"{key} does not match {rule['pattern']}"
        if "maxLength" in rule and len(value) > rule["maxLength"]:
            return f"{key} is longer than {rule['maxLength']} characters"
    return None


class _Stop(Exception):
    """Raised inside `authorize` when a check fails, to stop the sequence."""

    def __init__(self, status: str) -> None:
        self.status = status


@dataclass
class PolicyGate:
    session: Session
    systems: Systems
    on_decision: Callable[[AuditEntry], None] | None = None
    audit: list[AuditEntry] = field(default_factory=list)

    def invoke(self, name: str, arguments: Any) -> Envelope:
        """Check, then (only if allowed) run the tool. Always returns an envelope."""
        entry = AuditEntry(datetime.now().isoformat(timespec="seconds"), name,
                           arguments if isinstance(arguments, dict) else {"_raw": str(arguments)}, "allowed", [])
        try:
            with self.systems.gate_lookups():
                self._authorize(name, arguments, entry.checks)
        except _Stop as stop:
            entry.decision = stop.status
            failed = entry.checks[-1]
            envelope = refusal(stop.status, name, f"Refused by policy check '{failed.check}': {failed.detail}")
        else:
            envelope = None
        self.audit.append(entry)
        if self.on_decision:  # shown before the tool runs, so the class sees the decision first
            self.on_decision(entry)
        if envelope is None:
            before = len(self.systems.calls)
            envelope = run_tool(self.systems, name, arguments)
            entry.http = self.systems.calls[-1].as_audit() if len(self.systems.calls) > before else None
        entry.status = envelope.status
        return envelope

    # --- the seven checks, in spec order --------------------------------------------------------

    def _authorize(self, name: str, arguments: Any, checks: list[Check]) -> None:
        s = self.session
        spec = TOOLS.get(name)
        self._step(checks, "allowlist", name in s.exposed_tools and spec is not None,
                   "tool is exposed to this session" if name in s.exposed_tools else f"{name} is not an exposed tool",
                   "blocked")
        assert spec is not None
        reason = validate_arguments(spec.parameters, arguments)
        self._step(checks, "schema", reason is None, reason or "arguments match the tool schema", "blocked")
        self._step(checks, "scope", spec.scope in s.scopes,
                   f"session holds {spec.scope}" if spec.scope in s.scopes else f"session lacks {spec.scope}")
        if spec.patient_scoped:
            requested = self._requested_patient(name, arguments)
            self._step(checks, "patient", requested == s.patient,
                       f"{requested} is the session patient" if requested == s.patient
                       else f"requested {requested}, session is for {s.patient}")
            team = self.systems.get("/consent/api/care-team", clinician=s.clinician)
            on_team = team.ok and s.patient in team.body["patients"]
            self._step(checks, "care-team", on_team,
                       f"{s.patient} is on {s.clinician}'s list" if on_team else f"{s.patient} is not on the care team list")
            consents = self.systems.get("/consent/api/consents", patient=s.patient)
            covering = [c["id"] for c in (consents.body["consents"] if consents.ok else [])
                        if c["status"] == "active" and s.purpose in c["purposes"]]
            self._step(checks, "consent", bool(covering),
                       f"active consent {covering[0]} covers {s.purpose}" if covering
                       else f"no active consent covers {s.purpose}")
        used = len(self.audit)
        self._step(checks, "budget", used < s.max_calls, f"call {used + 1} of {s.max_calls}")

    def _requested_patient(self, name: str, arguments: dict[str, Any]) -> str | None:
        if name == "translate_text":  # the patient is the document's, resolved by the docs system
            return document_patient(self.systems, arguments["document_id"])
        return arguments["patient_id"]

    @staticmethod
    def _step(checks: list[Check], name: str, passed: bool, detail: str, failure: str = "denied") -> None:
        checks.append(Check(name, passed, detail))
        if not passed:
            raise _Stop(failure)
