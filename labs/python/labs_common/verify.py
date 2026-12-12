"""The verifier: four mechanical checks on a draft against the evidence the tools returned.

It cannot judge whether the draft is clinically right. It catches invented citations, invented
numbers and dates, and silence about missing data. A failure never raises: the caller marks the
draft FAILED VERIFICATION and tells the reviewer why.
"""
from __future__ import annotations

import re

from .policy import Check
from .tools import Envelope

_CITATION = re.compile(r"\[([A-Za-z]+/[^\s\]]+)\]")  # [Observation/a1c-nov]; skips "[superseded by ...]"
_MEASURE = re.compile(r"\d+(?:\.\d+)?\s*(?:%|mg/dL|mmHg|kg)")
_ISO_DATE = re.compile(r"\d{4}-\d{2}-\d{2}")
_ACKNOWLEDGEMENTS = ("missing", "not available", "no ", "denied", "could not")


def _squash(text: str) -> str:
    """Compare '7.1 %' and '7.1%' as equal."""
    return re.sub(r"\s+", "", text).lower()


def recovered(envelopes: list[Envelope]) -> list[Envelope]:
    """`blocked` or `error` attempts that a later call to the same tool answered with `ok`: not a gap."""
    return [env for i, env in enumerate(envelopes)
            if env.status in ("blocked", "error") and any(later.tool == env.tool and later.status == "ok"
                                                          for later in envelopes[i + 1:])]


def gaps(envelopes: list[Envelope]) -> list[Envelope]:
    """Tools that returned no data, failed or were denied, and were not recovered by a retry."""
    retried = recovered(envelopes)
    return [env for env in envelopes if env.status in ("no_data", "error", "denied") and env not in retried]


def verify_draft(draft: str, envelopes: list[Envelope]) -> list[Check]:
    evidence = [e for env in envelopes for e in env.evidence]
    known_ids = {e.id for e in evidence}
    cited = _CITATION.findall(draft)

    unknown = sorted(set(cited) - known_ids)
    checks = [Check("citations exist", not unknown,
                    f"not in the evidence: {', '.join(unknown)}" if unknown else f"{len(set(cited))} citation(s), all returned by a tool")]

    checks.append(Check("evidence is cited", not evidence or bool(set(cited) & known_ids),
                        "draft cites at least one evidence item" if set(cited) & known_ids
                        else ("no evidence was returned, so nothing to cite" if not evidence else "draft cites no evidence")))

    haystack = _squash(" ".join(e.summary for e in evidence))
    claims = _MEASURE.findall(draft) + _ISO_DATE.findall(draft)
    unsupported = sorted({c for c in claims if _squash(c) not in haystack})
    checks.append(Check("numbers and dates", not unsupported,
                        f"not found in any evidence summary: {', '.join(unsupported)}" if unsupported
                        else f"{len(claims)} number(s) and date(s), all found in the evidence"))

    missing = [env.tool for env in gaps(envelopes)]
    acknowledged = not missing or any(word in draft.lower() for word in _ACKNOWLEDGEMENTS)
    checks.append(Check("gaps acknowledged", acknowledged,
                        f"draft mentions the gaps ({', '.join(missing)})" if missing and acknowledged
                        else ("no gaps to acknowledge" if not missing else f"draft is silent about: {', '.join(missing)}")))
    return checks


# --- translation reading aid (lab 04, other-language) -----------------------------------------------

_PAIR = re.compile(r'^"(?P<src>.*)" → (?:"(?P<out>.*)"|\(no translation available\))$', re.S)
_NUMBER_OR_DATE = re.compile(r"\d[\d\-:./,]*\d|\d")
_UNIT = re.compile(r"\b(?:mg|mcg|ml|mL|kg|IU)\b|%|mg/dL|mmHg")


def translation_pairs(envelopes: list[Envelope]) -> list[tuple[str, str | None]]:
    """(original, English or None) for every sentence a translate_text call returned."""
    pairs = []
    for env in envelopes:
        for item in env.evidence if env.tool == "translate_text" else []:
            if match := _PAIR.match(item.summary):
                pairs.append((match["src"], match["out"]))
    return pairs


def check_translation(pairs: list[tuple[str, str | None]]) -> Check:
    """Machine translation is a reading aid: every number, date and unit in the original must reappear."""
    original = " ".join(src for src, _ in pairs)
    english = " ".join(out or "" for _, out in pairs)
    wanted = _NUMBER_OR_DATE.findall(original) + _UNIT.findall(original)
    missing = sorted({token for token in wanted if token not in english})
    untranslated = sum(out is None for _, out in pairs)
    if missing or untranslated:
        parts = ([f"missing from the English: {', '.join(missing)}"] if missing else []) + \
                ([f"{untranslated} sentence(s) not translated"] if untranslated else [])
        return Check("translation: numbers, dates, units", False, "; ".join(parts))
    return Check("translation: numbers, dates, units", True,
                 f"all {len(wanted)} number(s), date(s) and unit(s) of the original appear in the English")
