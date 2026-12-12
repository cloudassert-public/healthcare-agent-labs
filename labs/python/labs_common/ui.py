"""Console experience, built on `rich`. One class so every lab looks and behaves the same.

Colour roles: cyan = the model, magenta = a tool call the model proposed, blue = an HTTP call to a
system, green = allowed/ok, red = denied/blocked/error, yellow = warnings and missing data,
grey = explanatory notes. Colour is never the only signal: marks and words repeat it.
"""
from __future__ import annotations

import json
import re
import shutil
import sys
import time
from contextlib import contextmanager
from types import SimpleNamespace
from typing import Any, Iterator, Sequence

from rich import box
from rich.console import Console
from rich.panel import Panel
from rich.rule import Rule
from rich.table import Table
from rich.text import Text

from .policy import AuditEntry, Check
from .settings import ModelChoice
from .systems import HttpCall
from .tools import Envelope, Evidence

MODEL, TOOL, HTTP, OK, BAD, WARN, NOTE = "cyan", "magenta", "blue", "green", "red", "yellow", "bright_black"
_STATUS_STYLE = {"ok": OK, "allowed": OK, "no_data": WARN, "error": BAD, "denied": BAD, "blocked": BAD}
_STATUS_MARK = {"ok": "✔", "allowed": "✔", "no_data": "!", "error": "✖", "denied": "✖", "blocked": "✖"}


def _style_for_http(status: int) -> str:
    return OK if 200 <= status < 300 else BAD


_INDIC = re.compile("[\u0900-\u0DFF]")  # Devanagari to Sinhala: Tamil, Hindi, Telugu, ...
_MARKDOWN = re.compile(r"\*\*(?P<bold>.+?)\*\*|(?P<cite>\[[A-Za-z]+/[^\s\]]+\])")


def model_text(raw: str) -> Text:
    """Light Markdown from a model, as styled console text.

    Built with `Text.append`, never by parsing markup, so square brackets in model output cannot raise
    a MarkupError or swallow a citation: the text is escaped by construction, then styled.
    Handles headings, bullets, **bold** and `[Kind/id]` citations (blue, the HTTP/evidence colour).
    """
    out = Text()
    for i, line in enumerate(raw.splitlines()):
        if i:
            out.append("\n")
        heading = re.match(r"\s*#{1,6}\s+(.*)", line)
        bullet = re.match(r"(\s*)[*\-]\s+(.*)", line)
        if heading:
            line, base = heading[1], "bold"
        elif bullet:
            out.append(f"{bullet[1]}• ")
            line, base = bullet[2], ""
        else:
            base = ""
        pos = 0
        for m in _MARKDOWN.finditer(line):
            out.append(line[pos:m.start()], style=base)
            if m["bold"] is not None:
                out.append(m["bold"], style="bold")
            else:
                out.append(m["cite"], style=HTTP)
            pos = m.end()
        out.append(line[pos:], style=base)
    return out


def _table(title: str, texts: Sequence[str] = ()) -> Table:
    """Tables with Tamil or other combining scripts lose their vertical lines: terminals disagree on the
    width of those characters, which would break the borders."""
    style = box.SIMPLE_HEAD if any(_INDIC.search(t) for t in texts) else box.HEAVY_HEAD
    return Table(title=title, title_justify="left", header_style="bold", expand=False, box=style)


class Ui:
    def __init__(self, yes: bool = False) -> None:
        # Cap the width so lines stay readable on a projector.
        self.console = Console(highlight=False, width=min(shutil.get_terminal_size((100, 24)).columns, 100))
        self.yes = yes or not sys.stdin.isatty()
        self._spinning = False

    # --- layout ---------------------------------------------------------------------------------

    def title(self, number: str, title: str) -> None:
        self.console.print()
        self.console.print(Rule(f"Lab {number}: {title}", style=MODEL))

    def banner(self, model: ModelChoice, fake_url: str, mode: str) -> None:
        if model.real:
            model_line = Text(f"Model: {model.name} (real model call, {model.where})", style=OK)
        else:
            model_line = Text(f"Model: {model.name} (no language model is called)", style=WARN)
        body = Text.assemble("Records: synthetic (fictional patients, not for clinical use)\n",
                             f"Systems: fake, {fake_url} ({mode})\n", model_line)
        self.console.print(Panel(body, border_style=NOTE, expand=False))
        self.note("A teaching lab for integration patterns. Not a clinical tool; no compliance claim is made.")

    def note(self, text: str) -> None:
        self.console.print(Text(f"  {text}", style=NOTE))

    def step(self, number: int | str, title: str) -> None:
        self.console.print(Text.assemble((f"\n{number}. ", "bold"), (title, "bold")))

    def say(self, text: str, style: str = "", indent: int = 3) -> None:
        self.console.print(Text(" " * indent + text, style=style))

    def json_block(self, data: Any, style: str = "", indent: int = 5) -> None:
        """Pretty JSON, wrapped to the screen width."""
        text = json.dumps(data, indent=2, ensure_ascii=False) if not isinstance(data, str) else data
        for line in text.splitlines():
            self.console.print(Text(" " * indent + line, style=style), soft_wrap=False, overflow="fold")

    # --- prompts --------------------------------------------------------------------------------

    def ask_text(self, label: str, default: str) -> str:
        prompt = Text.assemble((label, "bold"), (f" [{default}]", NOTE), ": ")
        if self.yes:
            self.console.print(prompt, Text(default), Text("  (default)", style=NOTE), sep="")
            return default
        return self.console.input(prompt).strip() or default

    def ask_choice(self, label: str, options: Sequence[str], default: str | None = None) -> str:
        """Numbered list; Enter takes the default (listed first)."""
        default = default or options[0]
        if self.yes:
            self.console.print(Text.assemble((label, "bold"), (f" [{default}]", NOTE), ": ", default,
                                             ("  (default)", NOTE)))
            return default
        self.console.print(Text(label, style="bold"))
        for i, option in enumerate(options, 1):
            self.console.print(Text(f"  {i}) {option}" + ("   <- default" if option == default else ""),
                                    style=OK if option == default else ""))
        while True:
            answer = self.console.input(Text(f"Choose 1-{len(options)} [{default}]: ")).strip()
            if not answer:
                return default
            if answer.isdigit() and 1 <= int(answer) <= len(options):
                return options[int(answer) - 1]
            if answer in options:
                return answer
            self.console.print(Text("  Please type a number from the list, or press Enter.", style=WARN))

    def confirm(self, label: str, auto_note: str) -> bool:
        """Yes/no, default yes. Unattended runs approve and say so."""
        if self.yes:
            self.console.print(Text.assemble((label, "bold"), (" [Y/n]: ", NOTE), "y", (f"  ({auto_note})", NOTE)))
            return True
        return self.console.input(Text.assemble((label, "bold"), (" [Y/n]: ", NOTE))).strip().lower() in ("", "y", "yes")

    def pause(self, enabled: bool) -> None:
        if enabled and not self.yes:
            self.console.input(Text("  Press Enter to continue ", style=NOTE))

    # --- progress -------------------------------------------------------------------------------

    @contextmanager
    def working(self, text: str, style: str = HTTP) -> Iterator[None]:
        """A spinner while waiting. Nested spinners are ignored: only the outer one shows."""
        if self._spinning or not self.console.is_terminal:
            yield
            return
        self._spinning = True
        try:
            with self.console.status(Text(text, style=style), spinner="dots", spinner_style=style):
                yield
        finally:
            self._spinning = False

    def http_done(self, call: HttpCall) -> None:
        target = call.url.split("//", 1)[-1].split("/", 1)[-1]
        status = call.status or "no answer"
        mark = "✔" if call.status and call.status < 400 else "✖"
        line = Text(f"   {mark} {call.method} /{target} -> {status} ({call.ms} ms)", style=_style_for_http(call.status))
        if call.gate:  # the gate's own consent and care-team lookups, not data retrieval
            line = Text.assemble(("   gate lookup ", NOTE), line.plain.strip(), style=NOTE)
        self.console.print(line, overflow="fold")

    def model_done(self, name: str, ms: int, proposed: int) -> None:
        what = f"proposed {proposed} tool call(s)" if proposed else "wrote an answer"
        self.console.print(Text(f"   ✔ {name} {what} ({ms} ms)", style=MODEL))

    def proposed(self, name: str, arguments: Any) -> None:
        self.console.print(Text(f"   model proposed: {name}({_compact(arguments)})", style=TOOL), overflow="fold")

    def envelope_line(self, env: Envelope) -> None:
        style = _STATUS_STYLE.get(env.status, "")
        extra = f": {env.message}" if env.message else f", {len(env.evidence)} evidence item(s)"
        self.console.print(Text(f"   {_STATUS_MARK.get(env.status, '?')} {env.tool} -> {env.status}{extra}", style=style),
                           overflow="fold")

    # --- tables and panels ----------------------------------------------------------------------

    def evidence_table(self, evidence: Sequence[Evidence], title: str = "Evidence") -> None:
        if not evidence:
            self.console.print(Text("  No evidence was returned.", style=WARN))
            return
        table = _table(title, [e.summary for e in evidence])
        for column in ("id", "kind", "date", "summary", "flags"):
            table.add_column(column, overflow="fold", max_width=44 if column == "summary" else 28)
        for e in evidence:
            table.add_row(Text(e.id), e.kind, e.date, Text(e.summary), Text(", ".join(e.flags), style=WARN))
        self.console.print(table)

    def checks_table(self, checks: Sequence[Check], title: str, pass_word: str = "pass") -> None:
        table = _table(title, [c.detail for c in checks])
        table.add_column("check")
        table.add_column("result")
        table.add_column("detail", overflow="fold", max_width=60)
        for c in checks:
            table.add_row(c.check, Text("✔ " + pass_word if c.passed else "✖ FAIL", style=OK if c.passed else BAD),
                          Text(c.detail))
        self.console.print(table)

    def gate_decision(self, entry: AuditEntry, detail: bool = True) -> None:
        """The gate's verdict on one proposed call: a table of the checks, or one line."""
        style = _STATUS_STYLE.get(entry.decision, "")
        if detail:
            self.console.print(Text(f"   gate decides on {entry.tool}({_compact(entry.arguments)})", style=NOTE), overflow="fold")
            self.checks_table(entry.checks, f"Policy gate: {entry.tool} -> {entry.decision.upper()}")
        else:
            passed = sum(c.passed for c in entry.checks)
            self.console.print(Text(f"   gate: {entry.decision.upper()} ({passed}/{len(entry.checks)} checks passed)",
                                    style=style))

    def request_log(self, rows: Sequence[dict[str, Any]], title: str = "Request log from the fake systems") -> None:
        if not rows:
            self.console.print(Text(f"{title}: no request reached any system.", style=WARN))
            return
        table = _table(title)
        for column in ("#", "system", "request", "status", "ms", "fault"):
            table.add_column(column, overflow="fold")
        for n, r in enumerate(rows, 1):  # numbered for this case, not the server's running sequence
            query = f"?{r['query']}" if r.get("query") else ""
            table.add_row(str(n), r["system"], Text(f"{r['method']} {r['path']}{query}"),
                          Text(str(r["status"]), style=_style_for_http(r["status"])), str(r["ms"]), r.get("fault") or "")
        self.console.print(table)

    def timeline_table(self, rows: Sequence[tuple[Any, ...]]) -> None:
        table = _table("Call timeline", [_compact(r[2]) for r in rows])
        for column in ("#", "tool", "arguments", "system", "status", "ms", "evidence"):
            table.add_column(column, overflow="fold", max_width=34 if column == "arguments" else None)
        for n, tool, args, system, status, ms, count in rows:
            table.add_row(str(n), Text(tool, style=TOOL), Text(_compact(args)), system,
                          Text(f"{_STATUS_MARK.get(status, '?')} {status}", style=_STATUS_STYLE.get(status, "")),
                          str(ms), str(count))
        self.console.print(table)

    def panel(self, body: str, title: str, style: str = MODEL) -> None:
        self.console.print(Panel(model_text(body), title=title, title_align="left", border_style=style, padding=(1, 2)))

    def summary(self, turns: int, tool_calls: int, systems: int, seconds: float, tokens: int | None) -> None:
        parts = [f"{turns} model turn(s)", f"{tool_calls} tool call(s)", f"{systems} system(s) reached",
                 f"{seconds:.1f} s", f"{tokens} tokens" if tokens else "tokens not reported"]
        self.console.print(Text("\nSummary: " + ", ".join(parts), style="bold"))

    def pipeline(self, names: Sequence[str]) -> "Pipeline":
        return Pipeline(self, names)

    def side_by_side(self, pairs: Sequence[tuple[str, str | None]], source: str, target: str) -> None:
        """Original beside translation, stacked: one numbered pair per sentence, original first.

        A two-column grid breaks when a terminal mis-measures Tamil. Untranslated sentences say so.
        """
        self.console.print(Text("\nOriginal beside English (a reading aid, not a replacement)", style="bold"))
        for n, (original, english) in enumerate(pairs, 1):
            self.console.print(Text.assemble(f"  {n}. ", (f"{source}  ", NOTE), original), overflow="fold")
            self.console.print(Text.assemble("     ", (f"{target}  ", NOTE),
                                             english or Text("(no translation available)", style=WARN)),
                               overflow="fold")
            self.console.print()

    def fail(self, message: str) -> None:
        self.console.print(Text(f"Error: {message}", style=BAD))


def _compact(arguments: Any) -> str:
    return json.dumps(arguments, ensure_ascii=False) if not isinstance(arguments, str) else arguments



class Pipeline:
    """A visible step list: every step goes from pending, to running, to done (or failed)."""

    def __init__(self, ui: Ui, names: Sequence[str]) -> None:
        self.ui, self.names = ui, list(names)
        ui.console.print(Text("\nPipeline: " + "  ›  ".join(f"○ {n}" for n in self.names), style=NOTE))

    @contextmanager
    def step(self, name: str) -> Iterator[SimpleNamespace]:
        label = f"[{self.names.index(name) + 1}/{len(self.names)}] {name}"
        self.ui.console.print(Text(f"\n▶ {label} ...", style="bold"))
        outcome, started = SimpleNamespace(detail=""), time.perf_counter()
        try:
            yield outcome
        except BaseException:
            self.ui.console.print(Text(f"✖ {label} failed", style=BAD))
            raise
        ms = round((time.perf_counter() - started) * 1000)
        self.ui.console.print(Text(f"✔ {label} done: {outcome.detail} ({ms} ms)", style=OK), overflow="fold")
