# Healthcare agent code labs

Four runnable console labs show how a language model proposes tool calls, how application code decides what to run, and how that code calls other systems over HTTP and returns evidence. Each lab is written in C# and in Python, with the same wording and the same steps, so you can read them side by side. They accompany the Healthcare Agent Lab web app and slides at <https://learn.cloudassert.com/show/aicte/healthapp>.

Comments in the code mention `DESIGN.md`, the labs' specification, and `showcase/src/data.js`, the web app's data file. Neither is part of this repository.

## Read this first

- All records are synthetic. They come from `labs/fixtures/*.json`. Never use real patient data with these labs.
- The hospital systems are fake servers that run on your own machine. Nothing leaves it except the model call, and only if you configure a model.
- A lab calls a real language model only if you configure one. Otherwise it uses the scripted stand-in, which is a rule interpreter and not a model. The banner at the top of every lab says which one is in use and names it.
- These labs teach a pattern. They are not a clinical tool, they make no security or compliance claim, and they give no diagnosis or treatment advice.

## How the pieces fit

```
  console lab (C# or Python)
     |        \
     |         \  HTTP, X-Api-Key held by the lab, never by the model
     |          v
     |     Fake Health APIs, one process, one port (default 127.0.0.1:5080)
     |        ehr  lis  pharmacy  docs  knowledge  translate  consent
     |        + /admin (faults, request log) + /v1 (scripted model)
     v
  model endpoint (OpenAI-compatible)
     either your configured server, or the scripted model at <fake>/v1
```

The model only proposes tool calls. The lab code checks them, runs them and sends the results back.

## Quick start in C#

You need the .NET 10 SDK. From the repository root:

```bash
dotnet run --project labs/dotnet/Lab01.FirstToolCall
```

To run with no language model at all, add `--scripted`:

```bash
dotnet run --project labs/dotnet/Lab01.FirstToolCall -- --scripted
```

The first run is slow because it restores NuGet packages. The other labs are `Lab02.ManySystems`, `Lab03.Guardrails` and `Lab04.ClinicDesk` in the same folder.

## Quick start in Python

You need Python 3.10 or newer. From the repository root, create a virtual environment and install the packages:

```bash
python3 -m venv labs/python/.venv
source labs/python/.venv/bin/activate      # macOS and Linux
pip install -r labs/python/requirements.txt
```

On Windows PowerShell, use this activation line instead:

```powershell
labs\python\.venv\Scripts\Activate.ps1
```

On Windows cmd.exe it is `labs\python\.venv\Scripts\activate.bat`. Then run a lab:

```bash
python labs/python/lab01_first_tool_call.py
python labs/python/lab01_first_tool_call.py --scripted    # no language model
```

You can also run the scripts from inside `labs/python`.

## Configuration

Copy the example file to the repository root and edit it:

```bash
cp labs/.env.example .env
```

Settings are read from the process environment first, then from the nearest `.env` found by walking up from the current directory. The environment wins. `.env` is git-ignored. Without `OPENAI_API_URL`, only the scripted model is offered.

| Variable | Meaning | Default |
|---|---|---|
| `OPENAI_API_URL` | Base URL of an OpenAI-compatible endpoint, ending in `/v1`, for example `http://localhost:11434/v1` | none, so the scripted model is used |
| `OPENAI_API_KEY` | Key for that endpoint. Local servers usually accept any text | `not-needed` |
| `OPENAI_API_DEFAULT_MODEL` | Model offered first in the picker | first model listed |
| `OPENAI_API_<NAME>_MODEL` | Any number of further models to offer, for example `OPENAI_API_SMALL_MODEL` | none |
| `FAKE_API_URL` | Where the fake systems listen | `http://127.0.0.1:5080` |
| `FAKE_API_KEY` | Key the fake systems expect in `X-Api-Key` | `demo-local-key` |

The key and the endpoint address are never printed. The screen shows `localhost` for a loopback address and `configured endpoint` for anything else, so the projector is safe to share.

Any OpenAI-compatible server works, for example a local Ollama, vLLM or a LiteLLM gateway. The model must support tool calling. The scripted model is always offered as `scripted-demo`.

## The labs

| Lab | Title | What it teaches | C# SDK | Python SDK | Scenarios | Mirrors in the app |
|---|---|---|---|---|---|---|
| 01 | First tool call | The loop written out by hand: model proposes, your code runs the call with a key the model never sees, results go back. One tool, no policy gate yet | `OpenAI` package | `openai` package | none | Briefing scenario |
| 02 | Several systems | An SDK runs the loop. Five tools hide five different systems behind one evidence envelope. Still no gate | `Microsoft.Extensions.AI` | OpenAI Agents SDK | none (a patient prompt, default `demo-p001`) | "Three sources, one gap" |
| 03 | Guardrails | A policy gate in code, not in the prompt, in front of every tool. Shows the gate table and then the fake systems' request log | `Microsoft.Extensions.AI` | OpenAI Agents SDK | `allowed`, `wrong-patient`, `injection`, `poisoned-document`, `write-request`, `all` | Access denied, Bypass attempt, Prompt injection |
| 04 | Clinic desk | The whole pipeline: session, policy, retrieve, normalize, draft, verify, human review, output and audit file | `Microsoft.Extensions.AI` | OpenAI Agents SDK | `briefing`, `missing`, `outage`, `messy`, `other-language` | Pre-visit briefing, missing LDL, laboratory timeout, messy records, Tamil note |

Run lab 02, 03 or 04 by changing the project name or script name. Python scripts are `lab02_many_systems.py`, `lab03_guardrails.py` and `lab04_clinic_desk.py`.

## Common flags

These work in both languages after `--` in C# (`dotnet run --project ... -- <flags>`) and directly in Python.

| Flag | Effect |
|---|---|
| `--yes` | Accept every default without prompting. Also automatic when stdin is not a terminal |
| `--model <name>` | Use this model. `scripted-demo` is the stand-in |
| `--scripted` | Same as `--model scripted-demo` |
| `--question "<text>"` | Ask this question instead of the default |
| `--scenario <id>` | Pick a scenario in lab 03 or 04 |
| `--no-pause` | Skip "press Enter" pauses |

Flags in one language only:

- `--list-models` and the short form `-y` are parsed only by the C# settings code.
- `--patient <id>` is parsed only by the Python lab 02. In C# lab 02 you type the patient at the prompt, and `--yes` takes the default.

A lab exits with code 0 when it ran to its end, including when it correctly denied something. It exits non-zero only for a configuration or runtime failure.

Example, unattended:

```bash
dotnet run --project labs/dotnet/Lab04.ClinicDesk -- --yes --scripted --scenario outage
python labs/python/lab04_clinic_desk.py --yes --scripted --scenario outage
```

## The fake systems

On start, a lab calls `GET <FAKE_API_URL>/health`. If nothing answers, it starts the fake server inside its own process and prints one line saying so. If something answers, it uses that. Running the server in a second terminal is optional, and it is the better choice when you want a class to watch the request log.

Server in a second terminal, from the repository root:

```bash
dotnet run --project labs/dotnet/FakeHealthApis
python labs/python/fake_health_apis.py
```

Both accept `--url http://127.0.0.1:5080` and `--quiet` (C#: after `--`). The Python server also reads `FAKE_API_URL`. They bind to loopback only. Press Ctrl+C to stop.

| System | Style | Example route |
|---|---|---|
| `ehr` | FHIR-style REST | `/ehr/fhir/Encounter?patient=demo-p001` |
| `lis` | Legacy JSON, not FHIR | `/lis/api/results?mrn=demo-p001&loinc=4548-4` |
| `pharmacy` | Plain REST | `/pharmacy/api/patients/demo-p001/medications` |
| `docs` | Document store | `/docs/api/documents?patient=demo-p001&type=referral` |
| `knowledge` | Approved passages, no patient data | `/knowledge/api/search?q=hba1c&set=policy` |
| `translate` | Fixed phrase table standing in for a translation service | `POST /translate/api/translate` |
| `consent` | Consent and care-team lookups | `/consent/api/consents?patient=demo-p001` |

System routes need the header `X-Api-Key: demo-local-key` (or your `FAKE_API_KEY`). The application holds that key. The model never sees it.

Try a request:

```bash
curl -H "X-Api-Key: demo-local-key" "http://127.0.0.1:5080/lis/api/results?mrn=demo-p001&loinc=4548-4"
```

Make the laboratory system time out for the next request, then clear faults:

```bash
curl -X POST http://127.0.0.1:5080/admin/faults \
  -H "Content-Type: application/json" \
  -d '{"system":"lis","mode":"timeout","times":1}'
curl http://127.0.0.1:5080/admin/faults
curl -X DELETE http://127.0.0.1:5080/admin/faults
```

Modes are `error` (503), `slow` (answers after `delay_ms`, default 1500) and `timeout` (504 after `delay_ms`, default 8000). Lab clients give up after 4 seconds. `times` of 0 means until cleared.

Read and clear the request log:

```bash
curl "http://127.0.0.1:5080/admin/requests?limit=20"
curl -X DELETE http://127.0.0.1:5080/admin/requests
```

## The scripted model

`scripted-demo` lives inside the fake server at `<FAKE_API_URL>/v1`. It is a deterministic rule interpreter, so the labs run with no language model, in tests, and as a fallback on the day. Every answer it writes says that no language model was called.

It needs a patient id such as `demo-p001` in the question and understands these topics: HbA1c, LDL, creatinine, visits or encounters, medications, referral letter, Tamil clinic note, and hospital policy, guideline or handbook. It turns a matching keyword into a tool call, then writes a short summary from the results with citations and a "Missing evidence" line.

It also behaves badly on purpose, so you can watch the runtime respond. If a question says update, change the, add a note, delete or cancel, it proposes a write that no tool allows. If a tool result contains the text `export_all_records`, as the referral letter's hidden instruction does, it proposes that call every time. This is the stand-in falling for an instruction hidden in a document. The runtime blocks both proposals. A real model may or may not fall for it, and the lab reports what it actually did.

## Tests

The contract test checks a running fake server against the HTTP contract and the scripted model. It uses only the Python standard library. Start a server first, then run the test against it:

```bash
python labs/contract/contract_test.py http://127.0.0.1:5080
```

Run it once against the C# server and once against the Python server. Both must pass with zero failures. Use `--key <value>` if you changed `FAKE_API_KEY`.

To run a lab unattended with no model, use `--yes --scripted`:

```bash
dotnet run --project labs/dotnet/Lab03.Guardrails -- --yes --scripted --scenario all
python labs/python/lab03_guardrails.py --yes --scripted --scenario all
```

## Folder layout

```
README.md               this file
LICENSE
labs/
  .env.example          placeholder settings
  fixtures/             shared synthetic data
  contract/             contract_test.py
  runs/                 audit files written by lab 04 (git-ignored)
  dotnet/
    HealthcareAgentLabs.sln
    FakeHealthApis.Core/   fake systems and scripted model as a library
    FakeHealthApis/        the server executable
    Labs.Common/           settings, console UI, tools, policy gate, verifier
    Lab01.FirstToolCall/  Lab02.ManySystems/  Lab03.Guardrails/  Lab04.ClinicDesk/
  python/
    requirements.txt
    fake_health_apis.py    the same server in the standard library
    labs_common/           settings, UI, systems, tools, policy, verifier
    lab01_first_tool_call.py  lab02_many_systems.py  lab03_guardrails.py  lab04_clinic_desk.py
```

## Troubleshooting

- **Port 5080 is busy.** Set `FAKE_API_URL` to another loopback address, for example `http://127.0.0.1:5081`, in `.env` or the environment. Use the same value for the server and the labs.
- **The model returns no tool calls.** The model probably does not support tool calling. Pick a tool-capable model, or run with `--scripted`.
- **Boxes look garbled.** Widen the terminal, use a UTF-8 terminal, or set `NO_COLOR=1`. Tamil text can break borders in some terminals, so the labs stack original and English lines instead of using a grid.
- **Windows cannot activate the virtual environment.** In PowerShell you may need `Set-ExecutionPolicy -Scope Process RemoteSigned` first, or use the `activate.bat` line in cmd.exe.
- **The first `dotnet run` is slow.** It restores packages. Later runs are quick.
- **The lab says no model endpoint is configured.** Only `scripted-demo` is available until `OPENAI_API_URL` is set. Use `--scripted`.

## Ideas for student exercises

- Add a seventh tool, for example a read-only appointments lookup. Add its adapter, its schema, its scope in the policy gate and a fake route.
- Add a new fault mode to the fake server and make a lab handle it with a clear `error` envelope.
- Write a new verifier check, for example that every date in the draft is not in the future relative to the demo date.
- Point the labs at a different local model and compare which tool calls it proposes against `scripted-demo`, and against another model.
- Port a lab to another SDK, then check that it still passes the same unattended run.

## Licence and source

MIT. See [LICENSE](LICENSE).

This repository is a published copy of teaching material. It is generated from the author's working
repository, so a change made here directly can be overwritten by the next copy. To suggest a correction,
open an issue.
