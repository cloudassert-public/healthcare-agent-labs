"""Start-up shared by every lab: flags, settings, fake systems, model choice, banner."""
from __future__ import annotations

import argparse
import sys
from dataclasses import dataclass
from typing import Callable

from .settings import SCRIPTED, ModelChoice, Settings, load_settings
from .systems import Systems, ensure_fake_apis
from .ui import Ui


@dataclass
class Lab:
    args: argparse.Namespace
    settings: Settings
    ui: Ui
    systems: Systems
    choice: ModelChoice


def start(number: str, title: str, doc: str, add_args: Callable[[argparse.ArgumentParser], None] | None = None) -> Lab:
    """Parse the common flags (spec section 3), start or find the fake systems, pick a model, print the banner."""
    parser = argparse.ArgumentParser(description=doc.strip().splitlines()[0],
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--yes", action="store_true", help="accept every default without prompting")
    parser.add_argument("--model", help="model name; the scripted stand-in is 'scripted-demo'")
    parser.add_argument("--scripted", action="store_true", help="same as --model scripted-demo")
    parser.add_argument("--question", help="the question to ask")
    parser.add_argument("--no-pause", action="store_true", help="skip 'press Enter' pauses")
    if add_args:
        add_args(parser)
    args = parser.parse_args()

    settings = load_settings()
    ui = Ui(yes=args.yes)
    systems = Systems(settings, spinner=ui.working, on_call=ui.http_done)
    mode = ensure_fake_apis(settings)

    ui.title(number, title)
    wanted = SCRIPTED if args.scripted else args.model
    default = settings.models[0] if settings.models else SCRIPTED
    name = wanted or ui.ask_choice("Model", settings.model_names(), default)
    try:
        choice = settings.choose(name)
    except ValueError as exc:
        ui.fail(str(exc))
        sys.exit(2)
    ui.banner(choice, settings.fake_url, mode)
    if mode == "embedded":
        ui.note("Nothing answered on the fake systems address, so they were started inside this process.")
    return Lab(args, settings, ui, systems, choice)


def run(lab: Lab, main: Callable[[Lab], None]) -> None:
    """Run the lab body. A configuration or runtime failure exits non-zero, with secrets scrubbed."""
    try:
        main(lab)
    except KeyboardInterrupt:
        sys.exit(130)
    except Exception as exc:  # noqa: BLE001 - last line of defence for a classroom tool
        message = f"{type(exc).__name__}: {exc}"
        for secret, label in ((lab.choice.base_url, "configured endpoint"), (lab.choice.api_key, "***")):
            message = message.replace(secret, label) if secret and secret != "not-needed" else message
        lab.ui.fail(message)
        sys.exit(1)
