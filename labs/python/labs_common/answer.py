"""Tidying model output before it is shown or checked."""
from __future__ import annotations

import re

_THINKING = re.compile(r"\A.*?(?:<channel\|>|</think>)", re.S)


def clean_answer(text: str) -> str:
    """Some endpoints leave the model's thinking markers in the text (`<|channel>thought ... <channel|>`)."""
    return _THINKING.sub("", text, count=1).strip()
