"""Lab 04: Clinic desk, end to end.

What it teaches
    The whole path a production system needs, as a visible pipeline:
    session -> policy -> retrieve -> normalize -> draft -> verify -> human review -> output + audit.
    The model drafts; the application builds the session, enforces policy, normalizes messy source
    data, checks the draft against the evidence, and leaves the release decision to a person.
    Five scenarios show the interesting failures: missing data, a system outage, duplicate and
    superseded records, and a clinic note in another language. Mirrors the standalone app's scenarios.

Run
    python lab04_clinic_desk.py                       # pick a scenario, then approve or reject
    python lab04_clinic_desk.py --yes --scripted --scenario outage
    python lab04_clinic_desk.py --yes --model <name> --scenario briefing
    Scenarios: briefing, missing, outage, messy, other-language. An audit file is written to labs/runs/.
"""
import json
from datetime import datetime
from pathlib import Path

from agents import Agent

from labs_common import lab
from labs_common.policy import PolicyGate, Session
from labs_common.sdk import SETTINGS, SYSTEM_PROMPT, AgentRun
from labs_common.tools import TOOLS
from labs_common.verify import check_translation, recovered, translation_pairs, verify_draft

RUNS = Path(__file__).resolve().parents[1] / "runs"
STEPS = ["session", "policy", "retrieve", "normalize", "draft", "verify", "review", "output"]
EXPANDED_SUMMARY = ("Prepare a pre-visit summary for demo-p001; include recent HbA1c, encounters and "
                    "medication record availability.")

# scenario id -> (patient, question)
SCENARIOS = {
    "briefing": ("demo-p001", "Prepare a pre-visit briefing for demo-p001: the recorded HbA1c history and the "
                              "latest visit. Cite the source records."),
    "missing": ("demo-p001", "For demo-p001, show the recorded LDL cholesterol results (LOINC 18262-6). If no "
                             "result is present, say that clearly. Do not infer a value."),
    "outage": ("demo-p001", EXPANDED_SUMMARY),
    "messy": ("demo-p003", "For demo-p003, show the latest creatinine, the encounters and the medications. "
                           "Cite the source records."),
    "other-language": ("demo-p003", "Show demo-p003's outside clinic note, written in Tamil, in English for a "
                                    "clinician who cannot read Tamil."),
}


def run_pipeline(lab_: lab.Lab, scenario: str, question: str) -> None:
    ui, systems = lab_.ui, lab_.systems
    patient = SCENARIOS[scenario][0]
    first_call = len(systems.calls)
    pipe = ui.pipeline(STEPS)

    with pipe.step("session") as s:
        # Built by trusted code from the signed-in clinician and the visit. Never from model output.
        session = Session(session_id=f"lab04-{scenario}", patient=patient, purpose="pre_visit_review",
                          exposed_tools=tuple(TOOLS))
        for key, value in session.as_audit().items():
            ui.say(f"{key}: {', '.join(value) if isinstance(value, (list, tuple)) else value}", style="bright_black")
        s.detail = f"clinician {session.clinician}, patient {patient}, purpose {session.purpose}"

    with pipe.step("policy") as s:
        gate = PolicyGate(session, systems, on_decision=lambda entry: ui.gate_decision(entry, detail=False))
        ui.note("Seven checks run before any tool reaches a system: allowlist, schema, scope, patient, "
                "care-team, consent, budget.")
        s.detail = f"gate armed for {len(session.exposed_tools)} read-only tools"

    run = AgentRun(ui, systems, lab_.choice, gate)
    agent = Agent(name="Records assistant", instructions=SYSTEM_PROMPT, model=run.model, model_settings=SETTINGS,
                  tools=run.function_tools(session.exposed_tools))
    with pipe.step("retrieve") as s:
        ui.note("The model proposes calls; the gate decides; allowed calls go to the systems; "
                "the model then drafts from the evidence.")
        draft = run.ask(agent, question)
        s.detail = f"{len(run.timeline)} tool call(s), {len(gate.audit)} gate decision(s)"

    evidence = [e for env in run.envelopes for e in env.evidence]
    with pipe.step("normalize") as s:
        ui.evidence_table(evidence)
        retried = recovered(run.envelopes)
        for env in run.envelopes:
            if env in retried:
                ui.say(f"{env.tool}: {env.status}, retried and succeeded. {env.message}", style="bright_black")
            elif env.status != "ok":
                ui.say(f"{env.tool}: {env.status}. {env.message}", style="yellow")
        flags = sorted({f for e in evidence for f in e.flags})
        s.detail = f"{len(evidence)} evidence item(s); flags: {', '.join(flags) or 'none'}"
        if flags:
            ui.note("Flags come from adapters, not from the model: a superseded preliminary result and a "
                    "possible duplicate visit are marked so nobody mistakes them for new facts.")

    pairs = translation_pairs(run.envelopes)
    with pipe.step("draft") as s:
        if pairs:
            ui.side_by_side(pairs, "ta", "en")
            ui.note("Tamil is only the example. The pattern is the same for any language pair.")
        ui.panel(draft, "Draft (not yet verified)")
        s.detail = f"{len(draft)} characters from {lab_.choice.name}"

    with pipe.step("verify") as s:
        checks = verify_draft(draft, run.envelopes) + ([check_translation(pairs)] if pairs else [])
        ui.checks_table(checks, "Verifier")
        failed = [c for c in checks if not c.passed]
        s.detail = "all checks passed" if not failed else f"{len(failed)} check(s) failed"

    with pipe.step("review") as s:
        if failed:
            status = "FAILED VERIFICATION"
            ui.say("A person is told why: " + "; ".join(f"{c.check} ({c.detail})" for c in failed), style="red")
        elif ui.confirm("Approve this draft?", "auto-approved for the unattended run" if ui.yes else ""):
            status = "APPROVED"
        else:
            status = "REJECTED"
        s.detail = status

    with pipe.step("output") as s:
        path = write_audit(lab_, scenario, question, session, gate, run, checks, status, draft, first_call)
        released = status == "APPROVED"
        ui.panel(f"Status: {status}\n" + ("Released to the clinician as a draft." if released
                                          else "NOT released. Nothing leaves this screen."),
                 "Outcome", style="green" if released else "red")
        s.detail = f"audit file {path.relative_to(RUNS.parent)}"
    run.print_summary()


def write_audit(lab_, scenario, question, session, gate, run, checks, status, draft, first_call) -> Path:
    """Everything needed to replay the decision. No key and no model endpoint address, ever."""
    RUNS.mkdir(exist_ok=True)
    path = RUNS / f"lab04-{scenario}-{datetime.now():%Y%m%d-%H%M%S}.json"
    record = {
        "lab": "04", "scenario": scenario, "question": question, "session": session.as_audit(),
        "model": {"name": lab_.choice.name, "real_model": lab_.choice.real},
        "gate_decisions": [e.as_audit() for e in gate.audit],
        "http_calls": lab_.systems.audit_calls()[first_call:],
        "evidence_ids": [e.id for env in run.envelopes for e in env.evidence],
        "verifier": [c.as_audit() for c in checks], "review_decision": status, "draft": draft,
    }
    path.write_text(json.dumps(record, indent=2, ensure_ascii=False), encoding="utf-8")
    return path


def main(lab_: lab.Lab) -> None:
    ui = lab_.ui
    scenario = lab_.args.scenario or ui.ask_choice("Scenario", list(SCENARIOS), "briefing")
    if scenario not in SCENARIOS:
        raise ValueError(f"Unknown scenario '{scenario}'. Choose one of: {', '.join(SCENARIOS)}")
    question = lab_.args.question or SCENARIOS[scenario][1]
    ui.say(question)
    try:
        if scenario == "outage":
            ui.note("Setup: the laboratory system is told to time out. Faults are cleared at the end.")
            lab_.systems.admin("POST", "/admin/faults", {"system": "lis", "mode": "timeout", "times": 0, "delay_ms": 4500})
        run_pipeline(lab_, scenario, question)
    finally:
        lab_.systems.admin("DELETE", "/admin/faults")  # also on error, so the next lab starts clean


if __name__ == "__main__":
    lab.run(lab.start("04", "Clinic desk, end to end", __doc__,
                      lambda p: p.add_argument("--scenario", help="briefing, missing, outage, messy, other-language")),
            main)
