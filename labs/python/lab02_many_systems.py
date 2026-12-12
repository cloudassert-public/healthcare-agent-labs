"""Lab 02: Several systems, and an SDK that runs the loop.

What it teaches
    In lab 01 you wrote the loop. Here the OpenAI Agents SDK runs it: it calls the model, executes
    the tools the model asks for, feeds the results back, and stops at a final answer. Your job shrinks
    to describing the tools. Five tools sit in front of five different systems (a FHIR-style record
    system, a legacy laboratory API, a pharmacy, a document store, a knowledge base). Each tool hides
    that system's quirks and returns the same evidence envelope. Mirrors the "Three sources, one gap"
    scenario of the standalone app.

What it does not have yet
    Still no policy gate. Lab 03 puts one in front of every tool.

Run
    python lab02_many_systems.py
    python lab02_many_systems.py --yes --scripted
    python lab02_many_systems.py --yes --model <name> --patient demo-p001
"""
from typing import Literal

from agents import Agent, function_tool

from labs_common import lab
from labs_common.sdk import SETTINGS, SYSTEM_PROMPT, AgentRun
from labs_common.tools import TOOLS

QUESTION = ("Prepare a pre-visit summary for {patient}; include recent HbA1c, encounters and "
            "medication record availability.")


def build_tools(run: AgentRun) -> list:
    """Five tools. Each is a typed Python function; the SDK turns the signature into a JSON schema.

    `run.call` runs the adapter for that system and returns the envelope as JSON text.
    """
    @function_tool(description_override=TOOLS["get_observations"].description)
    def get_observations(patient_id: str, code: Literal["4548-4", "18262-6", "2160-0"]) -> str:
        return run.call("get_observations", {"patient_id": patient_id, "code": code})

    @function_tool(description_override=TOOLS["get_encounters"].description)
    def get_encounters(patient_id: str) -> str:
        return run.call("get_encounters", {"patient_id": patient_id})

    @function_tool(description_override=TOOLS["get_medications"].description)
    def get_medications(patient_id: str) -> str:
        return run.call("get_medications", {"patient_id": patient_id})

    @function_tool(description_override=TOOLS["get_documents"].description)
    def get_documents(patient_id: str,
                      type: Literal["progress-note", "referral", "discharge-summary", "outside-note"]) -> str:
        return run.call("get_documents", {"patient_id": patient_id, "type": type})

    @function_tool(description_override=TOOLS["search_guidelines"].description)
    def search_guidelines(query: str, doc_set: Literal["policy", "discharge-education"]) -> str:
        return run.call("search_guidelines", {"query": query, "doc_set": doc_set})

    return [get_observations, get_encounters, get_medications, get_documents, search_guidelines]


def main(lab_: lab.Lab) -> None:
    ui = lab_.ui
    patient = lab_.args.patient or ui.ask_text("Patient", "demo-p001")
    question = lab_.args.question or ui.ask_text("Question", QUESTION.format(patient=patient))

    run = AgentRun(ui, lab_.systems, lab_.choice)
    agent = Agent(name="Records assistant", instructions=SYSTEM_PROMPT, model=run.model,
                  model_settings=SETTINGS, tools=build_tools(run))

    ui.step(1, "The SDK runs the loop: model, tools, model, ...")
    ui.note("You will see each model turn, each call it proposed, and each system that answered.")
    answer = run.ask(agent, question)

    ui.step(2, "What happened")
    ui.timeline_table(run.timeline)
    ui.evidence_table([e for env in run.envelopes for e in env.evidence])
    for env in run.envelopes:
        if env.status != "ok":
            ui.say(f"{env.tool}: {env.status}. {env.message}", style="yellow")
    ui.step(3, "The draft")
    ui.panel(answer, "Draft for clinician review")
    ui.note("The SDK handled the loop. Nothing yet stops a wrong-patient request: that is lab 03.")
    run.print_summary()


if __name__ == "__main__":
    lab.run(lab.start("02", "Several systems, SDK-managed loop", __doc__,
                      lambda p: p.add_argument("--patient", help="patient id, default demo-p001")), main)
