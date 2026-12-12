"""Configuration: process environment first, then the nearest `.env` above the current directory.

The model endpoint address and key are kept private on purpose. Nothing in this package prints
them; screens show `localhost` or `configured endpoint` instead (see `ModelChoice.where`).
"""
from __future__ import annotations

import os
import re
from dataclasses import dataclass, field
from pathlib import Path
from urllib.parse import urlparse

SCRIPTED = "scripted-demo"
DEFAULT_FAKE_URL = "http://127.0.0.1:5080"
DEFAULT_FAKE_KEY = "demo-local-key"
_MODEL_VAR = re.compile(r"^OPENAI_API_(?P<name>[A-Z0-9_]+)_MODEL$")


def find_dotenv(start: Path | None = None) -> Path | None:
    """Walk up from `start` (default: current directory) and return the first `.env`."""
    here = (start or Path.cwd()).resolve()
    for folder in (here, *here.parents):
        candidate = folder / ".env"
        if candidate.is_file():
            return candidate
    return None


def parse_dotenv(text: str) -> dict[str, str]:
    """Simple KEY=VALUE lines, `#` comments, optional single or double quotes."""
    values: dict[str, str] = {}
    for line in text.splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, _, value = line.partition("=")
        key = key.removeprefix("export ").strip()
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
            value = value[1:-1]
        values[key] = value
    return values


@dataclass(frozen=True)
class ModelChoice:
    """One model the lab can talk to. `repr` never shows the key or the address."""

    name: str
    base_url: str = field(repr=False)
    api_key: str = field(repr=False)
    real: bool

    @property
    def where(self) -> str:
        """Safe description of the endpoint for the screen."""
        host = urlparse(self.base_url).hostname or ""
        return "localhost" if host in ("localhost", "127.0.0.1", "::1") else "configured endpoint"


@dataclass(frozen=True)
class Settings:
    fake_url: str
    fake_key: str
    models: tuple[str, ...]  # real models, default first
    _api_url: str = field(repr=False, default="")
    _api_key: str = field(repr=False, default="not-needed")

    def model_names(self) -> list[str]:
        """Names offered in the picker: real models first (default first), then the scripted one."""
        return [*self.models, SCRIPTED]

    def choose(self, name: str) -> ModelChoice:
        """Turn a model name into endpoint details. Unknown names are an error, not a guess."""
        if name == SCRIPTED:
            return ModelChoice(SCRIPTED, self.fake_url.rstrip("/") + "/v1", "not-needed", real=False)
        if name not in self.models:
            raise ValueError(f"Unknown model '{name}'. Choose one of: {', '.join(self.model_names())}")
        return ModelChoice(name, self._api_url, self._api_key, real=True)


def load_settings(environ: dict[str, str] | None = None, dotenv: Path | None = None) -> Settings:
    """Environment wins over `.env`. Without OPENAI_API_URL only the scripted model is offered."""
    values: dict[str, str] = {}
    path = dotenv or find_dotenv()
    if path is not None:
        values.update(parse_dotenv(path.read_text(encoding="utf-8")))
    values.update(os.environ if environ is None else environ)

    api_url = values.get("OPENAI_API_URL", "").strip()
    models: list[str] = []
    if api_url:
        listed = [v for k, v in values.items() if (m := _MODEL_VAR.match(k)) and m["name"] != "DEFAULT" and v]
        first = values.get("OPENAI_API_DEFAULT_MODEL", "").strip()
        models = list(dict.fromkeys([m for m in [first, *listed] if m]))
    return Settings(
        fake_url=values.get("FAKE_API_URL", DEFAULT_FAKE_URL).rstrip("/"),
        fake_key=values.get("FAKE_API_KEY", DEFAULT_FAKE_KEY),
        models=tuple(models),
        _api_url=api_url,
        _api_key=values.get("OPENAI_API_KEY", "not-needed") or "not-needed",
    )
