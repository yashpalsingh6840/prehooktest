"""`final-summary` records a SHA-256 of each input it read, and refuses to merge an incomplete one."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path

from ssis_validator.cli import run_final_summary

GATE = {"package": "P", "gate": 1, "counts": {}, "findings": []}


def _setup(root: Path) -> Path:
    gates = root / "P" / "gates"
    gates.mkdir(parents=True)
    for g in (1, 2, 3):
        (gates / f"P.gate{g}.json").write_text(json.dumps({**GATE, "gate": g}), encoding="utf-8")
    ctx = root / "P" / "ai_context"
    ctx.mkdir(parents=True)
    (ctx / "P.ai-context.md").write_text("packet", encoding="utf-8")
    return ctx


def _summary(root: Path) -> dict:
    return json.loads((root / "P" / "final_review" / "P.final-summary.json").read_text(encoding="utf-8"))


def test_records_the_hash_of_every_input_it_read(tmp_path: Path):
    ctx = _setup(tmp_path)
    review = json.dumps([]).encode()
    (ctx / "P.ai-review.json").write_bytes(review)
    assert run_final_summary("P", str(tmp_path)) == 0
    inputs = _summary(tmp_path)["inputs"]
    assert inputs["aiReview"] == hashlib.sha256(review).hexdigest()
    assert inputs["packet"] == hashlib.sha256(b"packet").hexdigest()
    assert set(inputs) == {"gate1", "gate2", "gate3", "aiReview", "packet"}


def test_an_absent_review_is_recorded_as_null(tmp_path: Path):
    _setup(tmp_path)
    assert run_final_summary("P", str(tmp_path)) == 0
    assert _summary(tmp_path)["inputs"]["aiReview"] is None


def test_a_truncated_review_is_not_merged_and_the_old_summary_is_kept(tmp_path: Path, capsys):
    ctx = _setup(tmp_path)
    (ctx / "P.ai-review.json").write_text("[]", encoding="utf-8")
    assert run_final_summary("P", str(tmp_path)) == 0
    before = (tmp_path / "P" / "final_review" / "P.final-summary.json").read_text(encoding="utf-8")

    (ctx / "P.ai-review.json").write_text('[{"component": "X", "verd', encoding="utf-8")
    assert run_final_summary("P", str(tmp_path)) == 3
    assert "incomplete input" in capsys.readouterr().out
    assert (tmp_path / "P" / "final_review" / "P.final-summary.json").read_text(encoding="utf-8") == before
