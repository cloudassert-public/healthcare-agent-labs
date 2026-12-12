"""Lab 01: First tool call, the loop written out by hand.

What it teaches
    A language model never touches a system. It proposes a tool call as JSON. Your code runs it
    (here against the fake laboratory system, with a key only your code holds), and sends the result
    back so the model can answer. This file writes that loop out in full with the plain `openai`
    package. Mirrors the slides on tool calling and the "Briefing" scenario in the standalone app.

What it does not have yet
    No policy gate. The code runs whatever the model asks. Lab 03 fixes that.

Run (from the repo root or from labs/python)
    python lab01_first_tool_call.py                  # prompts, Enter accepts each default
    python lab01_first_tool_call.py --yes --scripted # unattended, no language model needed
    python lab01_first_tool_call.py --yes --model <name> --question "..."
"""
import json
import time

from openai import OpenAI

from labs_common import lab
from labs_common.answer import clean_answer
from labs_common.tools import Envelope, get_observations, refusal

QUESTION = "What is the latest HbA1c recorded for demo-p001? Cite the record."
SYSTEM = ("You are a read-only records assistant working on synthetic data. Use the tool for every fact, "
          "cite the evidence id in square brackets, and say plainly if nothing was found.")

# The one tool, defined inline: a name, a description, and a JSON schema for the arguments.
TOOL = {"type": "function", "function": {
    "name": "get_observations",
    "description": "Read recorded laboratory observations for an authorized synthetic patient. "
                   "4548-4 = HbA1c; 18262-6 = LDL cholesterol (direct); 2160-0 = creatinine. "
                   "An empty result does not mean a normal result.",
    "parameters": {"type": "object", "additionalProperties": False, "required": ["patient_id", "code"],
                   "properties": {"patient_id": {"type": "string", "pattern": "^demo-p[0-9]{3}$"},
                                  "code": {"type": "string", "enum": ["4548-4", "18262-6", "2160-0"]}}}}}


def run_tool(lab_: lab.Lab, name: str, arguments: dict) -> Envelope:
    """Step 3: the application, not the model, calls the laboratory system with its own key."""
    if name != "get_observations":
        return refusal("blocked", name, "This lab only has get_observations.")
    try:
        return get_observations(lab_.systems, **arguments)
    except TypeError:
        return Envelope("error", name, "lis", message="The arguments did not match the tool schema.")


def parse_arguments(raw: str | None) -> dict:
    """Models usually send valid JSON. When they do not, run the tool with no arguments and let it fail visibly."""
    try:
        parsed = json.loads(raw or "{}")
    except ValueError:
        return {}
    return parsed if isinstance(parsed, dict) else {}


def main(lab_: lab.Lab) -> None:
    ui, choice = lab_.ui, lab_.choice
    ui.note("There is no policy gate in this lab: the code runs whatever the model proposes.")
    question = lab_.args.question or ui.ask_text("Question", QUESTION)
    started, tokens, calls = time.perf_counter(), 0, 0

    ui.step(1, "The question goes to the model, together with the tool definition")
    ui.say(question)
    client = OpenAI(base_url=choice.base_url, api_key=choice.api_key, timeout=120)
    messages = [{"role": "system", "content": SYSTEM}, {"role": "user", "content": question}]

    answer = "(no answer after 6 model turns)"
    for turn in range(1, 7):  # at most 6 model turns
        t0 = time.perf_counter()
        with ui.working(f"Asking {choice.name} ...", "cyan"):
            response = client.chat.completions.create(model=choice.name, messages=messages, tools=[TOOL],
                                                      temperature=0.1, max_tokens=1500)
        message = response.choices[0].message
        tokens += response.usage.total_tokens if response.usage else 0
        if not message.tool_calls:
            ui.step(5, "The answer")
            ui.model_done(choice.name, round((time.perf_counter() - t0) * 1000), 0)
            answer = clean_answer(message.content or "")
            break
        ui.model_done(choice.name, round((time.perf_counter() - t0) * 1000), len(message.tool_calls))

        messages.append({"role": "assistant", "content": message.content, "tool_calls": [
            {"id": c.id, "type": "function", "function": {"name": c.function.name, "arguments": c.function.arguments}}
            for c in message.tool_calls]})
        for call in message.tool_calls:
            calls += 1
            arguments = parse_arguments(call.function.arguments)
            ui.step(2, "The model proposed a tool call. It only proposed it.")
            ui.json_block({"name": call.function.name, "arguments": arguments}, style="magenta")
            ui.note("Your code decides whether to run it.")
            ui.step(3, "The application calls the system (the key is held by the app, never by the model)")
            envelope = run_tool(lab_, call.function.name, arguments)
            ui.step(4, "The envelope sent back to the model")
            ui.json_block(json.loads(envelope.to_json()))
            messages.append({"role": "tool", "tool_call_id": call.id, "content": envelope.to_json()})
    else:
        ui.step(5, "No final answer within 6 model turns")

    ui.panel(answer, "Draft for clinician review")
    ui.summary(turn, calls, len({c.system for c in lab_.systems.calls}), time.perf_counter() - started, tokens or None)


if __name__ == "__main__":
    lab.run(lab.start("01", "First tool call, the loop by hand", __doc__), main)
