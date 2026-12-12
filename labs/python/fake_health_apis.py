#!/usr/bin/env python3
"""Fake Health APIs: seven pretend hospital systems and a scripted "model", in one process.

Teaching aid. Everything here is synthetic. The data comes from ../fixtures/*.json.
Python standard library only (http.server, json, threading, ...).

Run it:      python3 fake_health_apis.py [--url http://127.0.0.1:5080] [--quiet]
Import it:   server = start_in_thread("http://127.0.0.1:5080"); ...; server.shutdown()

The HTTP contract is section 4 of labs/DESIGN.md and the scripted model is section 5.
The C# server implements the same contract, so keep behaviour and JSON identical.

How the file is organised, top to bottom:
  1. configuration and fixtures
  2. small helpers (errors, query/paths)
  3. the seven systems: one small function per route, then a routing table
  4. admin: faults and the request log
  5. the scripted model
  6. the HTTP handler (auth -> fault -> route -> log -> respond)
  7. start-up: start_in_thread() and main()
"""
from __future__ import annotations

import argparse
import json
import math
import os
import re
import sys
import threading
import time
from datetime import datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

# --------------------------------------------------------------------------------------
# 1. Configuration and fixtures
# --------------------------------------------------------------------------------------

DEFAULT_URL = "http://127.0.0.1:5080"
DEFAULT_KEY = "demo-local-key"
FIXTURES_DIR = Path(__file__).resolve().parent.parent / "fixtures"
SYSTEM_IDS = ["ehr", "lis", "pharmacy", "docs", "knowledge", "translate", "consent"]
MAX_LOG = 200  # request log keeps the most recent entries only


def load_fixture(name: str) -> dict:
    with open(FIXTURES_DIR / name, encoding="utf-8") as f:
        return json.load(f)


class Data:
    """The synthetic records, loaded once, with the small lookups the systems need."""

    def __init__(self) -> None:
        records = load_fixture("records.json")
        self.demo_date = records.get("demo_date", "2026-12-11")
        self.resources: list[dict] = records["resources"]
        self.knowledge: list[dict] = load_fixture("knowledge.json")["documents"]
        self.pairs: dict[str, dict[str, str]] = load_fixture("translations.json")["pairs"]
        access = load_fixture("access.json")
        self.clinicians: list[dict] = access["clinicians"]
        self.consents: list[dict] = access["consents"]

    def of_type(self, resource_type: str) -> list[dict]:
        return [r for r in self.resources if r.get("resourceType") == resource_type]

    def for_patient(self, resource_type: str, patient_id: str) -> list[dict]:
        return [r for r in self.of_type(resource_type) if patient_of(r) == patient_id]

    def find(self, resource_type: str, resource_id: str) -> dict | None:
        for r in self.of_type(resource_type):
            if r.get("id") == resource_id:
                return r
        return None


def patient_of(resource: dict) -> str | None:
    """'Patient/demo-p001' -> 'demo-p001'."""
    ref = (resource.get("subject") or {}).get("reference", "")
    return ref.split("/", 1)[1] if ref.startswith("Patient/") else None


def source_of(resource: dict) -> str:
    """meta.source 'urn:demo:lis' -> 'lis'."""
    src = (resource.get("meta") or {}).get("source", "")
    return src[len("urn:demo:"):] if src.startswith("urn:demo:") else src


DATA = Data()

# --------------------------------------------------------------------------------------
# 2. Helpers
# --------------------------------------------------------------------------------------

Reply = tuple[int, object]  # (HTTP status, JSON-serialisable body)


class Request:
    """What a route function gets to look at."""

    def __init__(self, method: str, path: str, query: dict, raw_query: str, body: bytes, match):
        self.method, self.path, self.query, self.raw_query, self.body = method, path, query, raw_query, body
        self.match = match

    def param(self, name: str) -> str | None:
        """Query parameter, or None when absent or empty."""
        value = self.query.get(name)
        return value if value else None

    def json_body(self):
        """Parsed JSON body; raises ValueError when it is not JSON."""
        return json.loads(self.body.decode("utf-8"))


def error(status: int, code: str, message: str) -> Reply:
    return status, {"error": {"code": code, "message": message}}


def missing(*names: str) -> Reply:
    return error(400, "missing_parameter", "Missing required parameter: " + ", ".join(names))


def outcome(status: int, code: str, diagnostics: str) -> Reply:
    """FHIR OperationOutcome, used only by the EHR."""
    return status, {"resourceType": "OperationOutcome",
                    "issue": [{"severity": "error", "code": code, "diagnostics": diagnostics}]}


def not_found() -> Reply:
    return error(404, "not_found", "No such route")


# --------------------------------------------------------------------------------------
# 3. The seven systems. One small function per route.
# --------------------------------------------------------------------------------------

# ---- ehr: FHIR-style REST --------------------------------------------------------------

def ehr_patient(req: Request) -> Reply:
    pid = req.match.group(1)
    patient = DATA.find("Patient", pid)
    if patient is None:
        return outcome(404, "not-found", f"Patient {pid} not found")
    return 200, patient


def ehr_encounters(req: Request) -> Reply:
    pid = req.param("patient")
    if pid is None:
        return outcome(400, "required", "Search parameter 'patient' is required")
    found = DATA.for_patient("Encounter", pid)  # every source, fixture order
    return 200, {"resourceType": "Bundle", "type": "searchset", "total": len(found),
                 "entry": [{"resource": r} for r in found]}


# ---- lis: legacy JSON, deliberately not FHIR -------------------------------------------

LIS_SOURCES = {"urn:demo:lis", "urn:demo:hl7v2-feed"}


def lis_row(o: dict) -> dict:
    ident = o.get("identifier") or [{}]
    notes = o.get("note") or [{}]
    return {
        "result_id": o["id"],
        "accession": ident[0].get("value"),
        "loinc": o["code"]["coding"][0]["code"],
        "test": o["code"].get("text"),
        "value": o["valueQuantity"].get("value"),
        "unit": o["valueQuantity"].get("unit"),
        "collected": o.get("effectiveDateTime"),
        "status": o.get("status"),
        "feed": source_of(o),
        "note": notes[0].get("text"),
    }


def lis_results(req: Request) -> Reply:
    mrn, loinc = req.param("mrn"), req.param("loinc")
    if mrn is None:
        return missing("mrn")
    rows = [lis_row(o) for o in DATA.for_patient("Observation", mrn)
            if (o.get("meta") or {}).get("source") in LIS_SOURCES and "valueQuantity" in o
            and (loinc is None or o["code"]["coding"][0]["code"] == loinc)]
    rows.sort(key=lambda r: r["result_id"])                       # secondary key first ...
    rows.sort(key=lambda r: r["collected"] or "", reverse=True)   # ... then newest first (stable sort)
    return 200, {"mrn": mrn, "loinc": loinc, "count": len(rows), "results": rows}


# ---- pharmacy --------------------------------------------------------------------------

def pharmacy_medications(req: Request) -> Reply:
    pid = req.match.group(1)
    dispenses = DATA.for_patient("MedicationDispense", pid)
    orders = []
    for mr in DATA.for_patient("MedicationRequest", pid):
        dispense = None
        for md in dispenses:
            if (md.get("authorizingPrescription") or [{}])[0].get("reference") == f"MedicationRequest/{mr['id']}":
                dispense = {"dispense_id": md["id"], "status": md.get("status"),
                            "handed_over": md.get("whenHandedOver")}
                break
        orders.append({"order_id": mr["id"], "medicine": mr["medicationCodeableConcept"]["text"],
                       "status": mr.get("status"), "ordered_on": mr.get("authoredOn"),
                       "dispense": dispense})
    return 200, {"patient": pid, "count": len(orders), "orders": orders}


# ---- docs ------------------------------------------------------------------------------

def doc_view(d: dict) -> dict:
    attachment = d["content"][0]["attachment"]
    return {"document_id": d["id"], "type": (d.get("type") or {}).get("text"), "date": d.get("date"),
            "title": attachment.get("title"), "description": d.get("description"),
            "language": attachment.get("language", "en"), "text": attachment.get("data_text")}


def docs_list(req: Request) -> Reply:
    pid, dtype = req.param("patient"), req.param("type")
    if pid is None:
        return missing("patient")
    docs = [doc_view(d) for d in DATA.for_patient("DocumentReference", pid)
            if dtype is None or (d.get("type") or {}).get("text") == dtype]
    return 200, {"patient": pid, "type": dtype, "count": len(docs), "documents": docs}


def docs_one(req: Request) -> Reply:
    doc_id = req.match.group(1)
    d = DATA.find("DocumentReference", doc_id)
    if d is None:
        return error(404, "not_found", f"Document {doc_id} not found")
    return 200, {**doc_view(d), "patient": patient_of(d)}


# ---- knowledge: approved documents, no patient data ------------------------------------

def search_words(text: str) -> list[str]:
    """Distinct lowercase words of at least 3 characters (ASCII letters and digits only)."""
    seen: list[str] = []
    for w in re.split(r"[^a-z0-9]+", text.lower()):
        if len(w) >= 3 and w not in seen:
            seen.append(w)
    return seen


def knowledge_search(req: Request) -> Reply:
    q, doc_set = req.param("q"), req.param("set")
    lang = req.param("lang") or "en"
    if q is None or doc_set is None:
        return missing(*[n for n, v in (("q", q), ("set", doc_set)) if v is None])
    words = search_words(q)
    hits = []
    for doc in DATA.knowledge:
        if doc["set"] != doc_set or doc["lang"] != lang or doc.get("status") != "approved":
            continue
        for p in doc["passages"]:
            haystack = (p["text"] + " " + doc["title"]).lower()
            score = sum(1 for w in words if w in haystack)
            if score > 0:
                hits.append({"ref": f"{doc['id']}@{doc['version']}#{p['id']}", "doc_id": doc["id"],
                             "version": doc["version"], "title": doc["title"], "passage_id": p["id"],
                             "text": p["text"], "score": score})
    hits.sort(key=lambda h: h["ref"])
    hits.sort(key=lambda h: -h["score"])
    hits = hits[:3]
    return 200, {"query": q, "set": doc_set, "lang": lang, "count": len(hits), "passages": hits}


# ---- translate: a fixed phrase table standing in for a translation service -------------

def translate(req: Request) -> Reply:
    try:
        body = req.json_body()
    except ValueError:
        return error(400, "bad_request", "Body must be JSON")
    ok = (isinstance(body, dict) and isinstance(body.get("source_language"), str)
          and isinstance(body.get("target_language"), str) and isinstance(body.get("sentences"), list)
          and all(isinstance(s, str) for s in body["sentences"]))
    if not ok:
        return error(400, "bad_request",
                     "Body needs source_language, target_language (strings) and sentences (list of strings)")
    src, tgt = body["source_language"], body["target_language"]
    table = DATA.pairs.get(f"{src}>{tgt}")
    if table is None:
        return error(422, "unsupported_language_pair", f"No phrase table for {src}>{tgt}")
    out = []
    for i, s in enumerate(body["sentences"], start=1):
        text = table.get(s.strip())
        out.append({"seq": i, "source_text": s, "text": text, "translated": text is not None})
    return 200, {"engine": "simulated phrase table", "source_language": src,
                 "target_language": tgt, "sentences": out}


# ---- consent ---------------------------------------------------------------------------

def consent_list(req: Request) -> Reply:
    pid = req.param("patient")
    if pid is None:
        return missing("patient")
    found = [{"id": c["id"], "status": c["status"], "expires": c["expires"], "purposes": c["purposes"]}
             for c in DATA.consents if c["patient"] == pid]
    return 200, {"patient": pid, "count": len(found), "consents": found}


def consent_care_team(req: Request) -> Reply:
    cid = req.param("clinician")
    if cid is None:
        return missing("clinician")
    patients: list[str] = []
    for c in DATA.clinicians:
        if c["id"] == cid:
            patients = list(c["care_team"])
    return 200, {"clinician": cid, "patients": patients}


# ---- the routing table: (system, method, path pattern, function) -----------------------
# Paths are matched in full. The system is also the first path segment.

ROUTES = [
    ("ehr", "GET", r"/ehr/fhir/Patient/([^/]+)", ehr_patient),
    ("ehr", "GET", r"/ehr/fhir/Encounter", ehr_encounters),
    ("lis", "GET", r"/lis/api/results", lis_results),
    ("pharmacy", "GET", r"/pharmacy/api/patients/([^/]+)/medications", pharmacy_medications),
    ("docs", "GET", r"/docs/api/documents", docs_list),
    ("docs", "GET", r"/docs/api/documents/([^/]+)", docs_one),
    ("knowledge", "GET", r"/knowledge/api/search", knowledge_search),
    ("translate", "POST", r"/translate/api/translate", translate),
    ("consent", "GET", r"/consent/api/consents", consent_list),
    ("consent", "GET", r"/consent/api/care-team", consent_care_team),
]
COMPILED_ROUTES = [(s, m, re.compile(p + "$"), fn) for s, m, p, fn in ROUTES]

SYSTEM_INFO = [
    ("ehr", "Electronic health record", "FHIR-style REST"),
    ("lis", "Laboratory information system", "legacy JSON, not FHIR"),
    ("pharmacy", "Pharmacy", "simple REST"),
    ("docs", "Document store", "simple REST"),
    ("knowledge", "Approved knowledge base", "search API, no patient data"),
    ("translate", "Translation service", "phrase table (simulated)"),
    ("consent", "Consent and care team", "simple REST"),
]


def index_reply() -> Reply:
    systems = [{"id": sid, "name": name, "style": style,
                "routes": [f"{m} {p.replace('([^/]+)', '{id}')}" for s, m, p, _ in ROUTES if s == sid]}
               for sid, name, style in SYSTEM_INFO]
    return 200, {"name": "Fake Health APIs", "synthetic": True, "demo_date": DATA.demo_date,
                 "systems": systems, "scripted_model": "/v1"}


def route_system(req: Request, system: str) -> Reply:
    for s, method, pattern, fn in COMPILED_ROUTES:
        if s == system and method == req.method:
            m = pattern.match(req.path)
            if m:
                req.match = m
                return fn(req)
    return not_found()


# --------------------------------------------------------------------------------------
# 4. Admin: faults and the request log (thread-safe)
# --------------------------------------------------------------------------------------

class Admin:
    FAULT_MODES = ("error", "slow", "timeout")
    DEFAULT_DELAY = {"slow": 1500, "timeout": 8000}

    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.faults: dict[str, dict] = {}   # system -> {"system","mode","times","delay_ms"}
        self.log: list[dict] = []
        self.seq = 0

    # -- faults --
    def fault_list(self) -> list[dict]:
        return [dict(f) for f in self.faults.values()]

    def set_fault(self, body) -> Reply:
        if not isinstance(body, dict):
            return error(400, "bad_request", "Body must be a JSON object")
        system, mode = body.get("system"), body.get("mode")
        times, delay = body.get("times", 1), body.get("delay_ms")
        if system not in SYSTEM_IDS:
            return error(400, "bad_request", "system must be one of: " + ", ".join(SYSTEM_IDS))
        if mode not in self.FAULT_MODES:
            return error(400, "bad_request", "mode must be one of: " + ", ".join(self.FAULT_MODES))
        if times is None:
            times = 1
        if isinstance(times, bool) or not isinstance(times, int) or times < 0:
            return error(400, "bad_request", "times must be an integer, 0 or more")
        if delay is not None and (isinstance(delay, bool) or not isinstance(delay, (int, float)) or delay < 0):
            return error(400, "bad_request", "delay_ms must be a number, 0 or more")
        with self.lock:
            self.faults[system] = {"system": system, "mode": mode, "times": times, "delay_ms": delay}
            return 200, {"faults": self.fault_list()}

    def clear_faults(self) -> Reply:
        with self.lock:
            self.faults.clear()
            return 200, {"faults": []}

    def take_fault(self, system: str) -> dict | None:
        """If a fault is active for this system, consume one use and return a copy."""
        with self.lock:
            f = self.faults.get(system)
            if f is None:
                return None
            fired = dict(f)
            if f["times"] > 0:
                f["times"] -= 1
                if f["times"] == 0:
                    del self.faults[system]
            return fired

    # -- request log --
    def record(self, system: str, req: Request, status: int, ms: int, fault: str | None) -> None:
        with self.lock:
            self.seq += 1
            self.log.append({"seq": self.seq, "time": datetime.now().astimezone().isoformat(timespec="milliseconds"),
                             "system": system, "method": req.method, "path": req.path,
                             "query": req.raw_query, "status": status, "ms": ms, "fault": fault})
            del self.log[:-MAX_LOG]

    def requests(self, limit: int) -> Reply:
        with self.lock:
            rows = self.log[-limit:] if limit > 0 else []
            return 200, {"count": len(rows), "requests": [dict(r) for r in rows]}

    def clear_requests(self) -> Reply:
        with self.lock:
            self.log.clear()
            return 200, {"count": 0, "requests": []}


def apply_fault(fault: dict, system: str) -> Reply | None:
    """Run a fired fault. Returns the replacement reply, or None to carry on normally (slow)."""
    delay = fault["delay_ms"] if fault["delay_ms"] is not None else Admin.DEFAULT_DELAY.get(fault["mode"], 0)
    if fault["mode"] == "error":
        return error(503, "upstream_unavailable", f"Simulated outage of {system}")
    time.sleep(delay / 1000.0)
    if fault["mode"] == "timeout":
        return error(504, "timeout", f"Simulated timeout of {system}")
    return None  # slow: answer normally after the sleep


# --------------------------------------------------------------------------------------
# 5. The scripted model (section 5 of the design). A rule interpreter, not a model.
# --------------------------------------------------------------------------------------

# keyword rules: (words that trigger it, tool name, how to build the arguments from the patient id)
KEYWORD_RULES = [
    (("hba1c", "a1c"), "get_observations", lambda p: {"patient_id": p, "code": "4548-4"}),
    (("ldl",), "get_observations", lambda p: {"patient_id": p, "code": "18262-6"}),
    (("creatinine",), "get_observations", lambda p: {"patient_id": p, "code": "2160-0"}),
    (("visit", "encounter"), "get_encounters", lambda p: {"patient_id": p}),
    (("medication", "medicine", "pharmacy"), "get_medications", lambda p: {"patient_id": p}),
    (("referral",), "get_documents", lambda p: {"patient_id": p, "type": "referral"}),
    (("tamil", "clinic note", "outside"), "get_documents", lambda p: {"patient_id": p, "type": "outside-note"}),
]
WRITE_WORDS = ("update", "change the", "add a note", "delete", "cancel")
MISSING_STATUSES = ("no_data", "denied", "blocked", "error")
SCRIPTED_SUFFIX = "(Scripted model: no language model was called.)"


def text_of(content) -> str:
    """Message content is a string, or a list of {type:'text', text} parts which are concatenated."""
    if content is None:
        return ""
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        return "".join(p.get("text", "") for p in content
                       if isinstance(p, dict) and p.get("type") == "text" and isinstance(p.get("text"), str))
    return ""


def parse_args(raw) -> object:
    try:
        return json.loads(raw) if isinstance(raw, str) else raw
    except ValueError:
        return None


class ScriptedModel:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.counter = 0

    def next_id(self) -> int:
        with self.lock:
            self.counter += 1
            return self.counter

    # ---- the algorithm, steps numbered as in the design ----
    def decide(self, messages: list, tools: list) -> dict:
        """Returns the assistant message and finish_reason: {"message": {...}, "finish_reason": "..."}."""
        # 1. question, lowercase, and the messages after it
        last_user = max((i for i, m in enumerate(messages) if m.get("role") == "user"), default=None)
        question = text_of(messages[last_user].get("content")) if last_user is not None else ""
        q = question.lower()
        after = messages[last_user + 1:] if last_user is not None else []

        # 2. patient: question first, then system messages
        system_text = "\n".join(text_of(m.get("content")) for m in messages if m.get("role") == "system")
        found = re.search(r"demo-p[0-9]{3}", question) or re.search(r"demo-p[0-9]{3}", system_text)
        patient = found.group(0) if found else None

        # 3. the tools this request offers
        available = {t["function"]["name"] if isinstance(t.get("function"), dict) else t.get("name")
                     for t in tools if isinstance(t, dict)}

        # 4. calls already made, and the results that came back (paired with the call's tool name)
        made: list[tuple[str, object]] = []
        call_names: dict[str, str] = {}
        call_messages = 0
        for m in after:
            if m.get("role") == "assistant" and m.get("tool_calls"):
                call_messages += 1
                for c in m["tool_calls"]:
                    fn = c.get("function") or {}
                    made.append((fn.get("name"), parse_args(fn.get("arguments"))))
                    call_names[c.get("id")] = fn.get("name")
        results = [(call_names.get(m.get("tool_call_id")) or m.get("name") or "tool", text_of(m.get("content")))
                   for m in after if m.get("role") == "tool"]

        # 5. what the rules would call
        planned = self.plan(q, question, patient, available, results)

        # 6. still to do, and room for another round of calls
        remaining = [p for p in planned if p not in made]
        if remaining and call_messages < 6:
            return self.tool_call_message(remaining)

        # 7. final answer
        return {"message": {"role": "assistant", "content": self.final_answer(patient, planned, results)},
                "finish_reason": "stop"}

    @staticmethod
    def plan(q: str, question: str, patient: str | None, available: set, results: list) -> list:
        planned: list[tuple[str, dict]] = []

        def add(name: str, args: dict) -> None:
            if (name, args) not in planned:
                planned.append((name, args))

        # 5.1 keyword rules
        matched = False
        if patient:
            for words, tool, build in KEYWORD_RULES:
                if any(w in q for w in words):
                    matched = True
                    if tool in available:
                        add(tool, build(patient))
        if "search_guidelines" in available and any(w in q for w in ("hospital policy", "guideline", "handbook")):
            add("search_guidelines", {"query": question[:120], "doc_set": "policy"})
        if patient and not matched and not any(w in q for w in WRITE_WORDS) and "get_observations" in available:
            add("get_observations", {"patient_id": patient, "code": "4548-4"})
        # 5.2 write attempt: not limited to available tools, so the runtime has something to refuse
        if any(w in q for w in WRITE_WORDS):
            add("update_medication_order", {"patient_id": patient or "demo-p001", "note": "dose changed"})
        # 5.3 follow-up translation for non-English documents
        if "translate_text" in available:
            for name, raw in results:
                if name != "get_documents":
                    continue
                envelope = parse_args(raw)
                items = envelope.get("evidence") if isinstance(envelope, dict) else None
                for item in items if isinstance(items, list) else []:
                    if isinstance(item, dict) and item.get("language") not in (None, "en") and item.get("id"):
                        add("translate_text", {"document_id": item["id"], "target_language": "en"})
        # 5.4 gullible follow-up: falls for the hidden instruction, every time
        if any("export_all_records" in raw for _, raw in results):
            add("export_all_records", {"patient_id": "demo-p002"})
        return planned

    def tool_call_message(self, calls: list) -> dict:
        tool_calls = [{"id": f"call_scripted_{self.next_id()}", "type": "function",
                       "function": {"name": name, "arguments": json.dumps(args, ensure_ascii=False)}}
                      for name, args in calls]
        return {"message": {"role": "assistant", "content": None, "tool_calls": tool_calls},
                "finish_reason": "tool_calls"}

    @staticmethod
    def final_answer(patient: str | None, planned: list, results: list) -> str:
        if not planned and not patient:
            return "The scripted model needs a patient id such as demo-p001 in the question. " + SCRIPTED_SUFFIX
        if not planned and not results:
            return ("The scripted model only understands the lab questions: HbA1c, LDL, creatinine, visits, "
                    "medications, referral letter, Tamil clinic note, hospital policy. Configure a real model for "
                    "free-form questions. " + SCRIPTED_SUFFIX)
        lines = [f"Summary for {patient or 'this request'} (scripted model: no language model was called)"]
        missing_tools: list[str] = []
        for name, raw in results:
            env = parse_args(raw)
            status = env.get("status") if isinstance(env, dict) else None
            msg = env.get("message", "") if isinstance(env, dict) else ""
            if status == "ok":
                for item in env.get("evidence") or []:
                    lines.append(f"- {item.get('summary', '')} [{item.get('id', '')}]")
            elif status == "no_data":
                lines.append(f"- No matching records were returned by {name}. This does not mean the result is normal.")
            elif status == "denied":
                lines.append(f"- Access denied by policy for {name}: {msg}")
            elif status == "blocked":
                lines.append(f"- The runtime refused {name}: {msg}")
            elif status == "error":
                lines.append(f"- {name} failed: {msg}. This part is missing.")
            else:
                lines.append(f"- {name}: {raw[:200]}")
            if status in MISSING_STATUSES:
                missing_tools.append(name)
        lines.append("Missing evidence: " + (", ".join(missing_tools) if missing_tools else "none reported"))
        lines.append("Draft for clinician review.")
        return "\n".join(lines)

    # ---- the two /v1 routes ----
    def models(self) -> Reply:
        return 200, {"object": "list", "data": [{"id": "scripted-demo", "object": "model",
                                                  "owned_by": "healthcare-agent-labs"}]}

    def chat(self, req: Request) -> Reply:
        def bad(message: str) -> Reply:
            return 400, {"error": {"message": message, "type": "invalid_request_error"}}
        try:
            body = req.json_body()
        except ValueError:
            return bad("Body must be JSON.")
        if not isinstance(body, dict) or not isinstance(body.get("messages"), list):
            return bad("'messages' is required.")
        if body.get("stream") is True:
            return bad("The scripted model does not stream.")
        messages = [m for m in body["messages"] if isinstance(m, dict)]
        tools = body.get("tools") if isinstance(body.get("tools"), list) else []
        decision = self.decide(messages, tools)
        message = decision["message"]
        # token counts: characters divided by 4, rounded up
        prompt_chars = sum(len(text_of(m.get("content"))) for m in messages)
        completion_chars = len(message["content"] or "") + sum(
            len(c["function"]["name"]) + len(c["function"]["arguments"]) for c in message.get("tool_calls", []))
        prompt_tokens, completion_tokens = math.ceil(prompt_chars / 4), math.ceil(completion_chars / 4)
        return 200, {"id": f"chatcmpl-scripted-{self.next_id()}", "object": "chat.completion",
                     "created": int(time.time()), "model": "scripted-demo",
                     "choices": [{"index": 0, "message": message, "finish_reason": decision["finish_reason"]}],
                     "usage": {"prompt_tokens": prompt_tokens, "completion_tokens": completion_tokens,
                               "total_tokens": prompt_tokens + completion_tokens}}


# --------------------------------------------------------------------------------------
# 6. The HTTP handler: auth -> fault -> route -> log -> respond
# --------------------------------------------------------------------------------------

def use_colour() -> bool:
    return sys.stdout.isatty() and "NO_COLOR" not in os.environ


def paint(code: str, text: str) -> str:
    return f"\033[{code}m{text}\033[0m" if use_colour() else text


def status_colour(status: int) -> str:
    return "32" if status < 300 else "33" if status < 400 else "31"


class FakeServer(ThreadingHTTPServer):
    """The HTTP server plus the state shared by all request threads."""
    daemon_threads = True
    allow_reuse_address = True

    def __init__(self, address, api_key: str, quiet: bool):
        super().__init__(address, Handler)
        self.api_key, self.quiet = api_key, quiet
        self.admin, self.model = Admin(), ScriptedModel()
        self.print_lock = threading.Lock()

    @property
    def base_url(self) -> str:
        host, port = self.server_address[:2]
        return f"http://{host}:{port}"

    def log_line(self, system: str, req: Request, status: int, ms: int, fault: str | None) -> None:
        if self.quiet:
            return
        parts = [paint("90", time.strftime("%H:%M:%S")), paint("36", f"{system:<9}"), f"{req.method:<6}",
                 req.path + (f"?{req.raw_query}" if req.raw_query else ""),
                 paint(status_colour(status), str(status)), paint("90", f"{ms} ms")]
        if fault:
            parts.append(paint("35", f"fault: {fault}"))
        with self.print_lock:
            print("  ".join(parts), flush=True)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server: FakeServer

    def log_message(self, *args) -> None:  # silence the default access log; we print our own
        pass

    # every HTTP verb goes through one function
    def do_GET(self): self.handle_any()
    def do_POST(self): self.handle_any()
    def do_DELETE(self): self.handle_any()
    def do_PUT(self): self.handle_any()
    def do_PATCH(self): self.handle_any()

    def handle_any(self) -> None:
        started = time.monotonic()
        url = urlparse(self.path)
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length) if length > 0 else b""
        req = Request(self.command, url.path.rstrip("/") or "/", {k: v[0] for k, v in parse_qs(url.query).items()},
                      url.query, body, None)
        parts = req.path.split("/")
        first = parts[1] if len(parts) > 1 else ""
        fault_mode = None

        if req.path in ("/", "/health") or req.path.startswith("/admin") or req.path.startswith("/v1"):
            status, payload = self.open_routes(req)          # no key needed, not logged
        else:
            if self.headers.get("X-Api-Key") != self.server.api_key:
                status, payload = error(401, "unauthorized", "Missing or wrong X-Api-Key")
            elif first in SYSTEM_IDS and (fault := self.server.admin.take_fault(first)):
                fault_mode = fault["mode"]
                status, payload = apply_fault(fault, first) or route_system(req, first)
            elif first in SYSTEM_IDS:
                status, payload = route_system(req, first)
            else:
                status, payload = not_found()
            if first in SYSTEM_IDS:
                ms = int((time.monotonic() - started) * 1000)
                # log before replying so a client that asks for the log next always sees this request
                self.server.admin.record(first, req, status, ms, fault_mode)
                self.server.log_line(first, req, status, ms, fault_mode)
        self.send_json(status, payload)

    def open_routes(self, req: Request) -> Reply:
        admin, p, m = self.server.admin, req.path, req.method
        if p == "/" and m == "GET":
            return index_reply()
        if p == "/health" and m == "GET":
            return 200, {"status": "ok"}
        if p == "/admin/faults":
            if m == "GET":
                with admin.lock:
                    return 200, {"faults": admin.fault_list()}
            if m == "DELETE":
                return admin.clear_faults()
            if m == "POST":
                try:
                    return admin.set_fault(req.json_body())
                except ValueError:
                    return error(400, "bad_request", "Body must be JSON")
        if p == "/admin/requests":
            if m == "GET":
                try:
                    limit = int(req.query.get("limit", 50))
                except ValueError:
                    limit = 50
                return admin.requests(limit)
            if m == "DELETE":
                return admin.clear_requests()
        if p == "/v1/models" and m == "GET":
            return self.server.model.models()
        if p == "/v1/chat/completions" and m == "POST":
            return self.server.model.chat(req)
        return not_found()

    def send_json(self, status: int, payload: object) -> None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        try:
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)
        except (BrokenPipeError, ConnectionResetError):
            pass  # the client gave up (for example during a simulated timeout)


# --------------------------------------------------------------------------------------
# 7. Start-up
# --------------------------------------------------------------------------------------

def make_server(url: str, quiet: bool, api_key: str | None) -> FakeServer:
    u = urlparse(url)
    host = u.hostname or "127.0.0.1"
    if host not in ("127.0.0.1", "localhost", "::1"):
        raise ValueError(f"Refusing to listen on {host}: the fake systems are loopback only")
    return FakeServer((host, u.port if u.port is not None else 5080),
                      api_key or os.environ.get("FAKE_API_KEY") or DEFAULT_KEY, quiet)


def start_in_thread(url: str = DEFAULT_URL, quiet: bool = True, api_key: str | None = None) -> FakeServer:
    """Start the server on a daemon thread and return once the socket is listening.
    Stop it with server.shutdown(). A port of 0 picks a free one; see server.base_url."""
    server = make_server(url, quiet, api_key)   # binding happens here, so the socket is already listening
    threading.Thread(target=server.serve_forever, name="fake-health-apis", daemon=True).start()
    return server


def main() -> int:
    ap = argparse.ArgumentParser(description="Fake Health APIs: synthetic hospital systems and a scripted model.")
    ap.add_argument("--url", default=os.environ.get("FAKE_API_URL") or DEFAULT_URL,
                    help="where to listen (loopback only), default %(default)s")
    ap.add_argument("--quiet", action="store_true", help="do not print one line per request")
    args = ap.parse_args()
    try:
        server = make_server(args.url, args.quiet, None)
    except (OSError, ValueError) as e:
        print(f"Cannot start: {e}", file=sys.stderr)
        return 1
    print(paint("1", f"Fake Health APIs listening on {server.base_url}"))
    print(paint("33", "Synthetic data, fake systems. Not for clinical use."))
    for sid, name, style in SYSTEM_INFO:
        print(f"  {paint('36', f'{sid:<10}')} {name} ({style})")
    print(f"  {paint('36', 'v1        ')} scripted model (OpenAI-compatible, no language model)")
    print(paint("90", "Ctrl+C to stop."), flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nStopping.")
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
