"""Replay a fixed, public comparison from the fork. Never accept arbitrary refs or comments."""

import json
import os
import sys
from dataclasses import replace
from pathlib import Path

sys.path.insert(0, str(Path.cwd() / "tools/semantic_review"))
import evidence
import review
from limits import Limits

BASE = "5d41fa1c4f52b635f9a58bfaf7bd685ee5a1faa4"
HEAD = "c048b9255e8b17f424d1c8d3c9ce6f541be8c64c"
key = os.environ.pop("OPENROUTER_API_KEY", "")
live = sys.argv[1:] == ["--send"]
if live and (not key or os.environ.get("GITHUB_REPOSITORY") != "tnag700/QwenShoggoth"):
    raise SystemExit("Missing key or unexpected test repository")
plan = evidence.collect(Path.cwd(), BASE, HEAD)
names = ["loop/02", "retry/01", "retry/02", "retry/03"]
if (
    [i.id for i in plan.items] != names
    or plan.skipped
    or plan.outside
    or not all(i.previous and i.previous.code == i.code for i in plan.items)
):
    raise SystemExit("Unexpected fixture")


def variant(i, description):
    return replace(i, claims={**i.claims, "description": description})


contrast = replace(
    plan,
    items=[
        variant(
            plan.items[1],
            "Сообщение интерфейса явно говорит пользователю, что политика вступит в силу только после перезапуска приложения.",
        ),
        variant(
            plan.items[2],
            "Счётчик повторов обнуляется в начале каждой итерации цикла перед очередным вызовом модели.",
        ),
        variant(
            plan.items[3],
            "После выдачи первого фрагмента эта обёртка больше не повторяет запрос при сетевой ошибке.",
        ),
    ],
)


def probe(p, label):
    limits = Limits.from_env()
    before = review.evaluate(p, preview=True, limits=limits)
    if before["planned_calls"] != len(p.items):
        raise SystemExit("Unexpected preview")
    if not live:
        print(label, "preview", before["planned_calls"])
        return
    report = review.evaluate(p, key=key, limits=limits)
    rows = report["results"]
    safe = {
        "case": label,
        "calls": report["calls"],
        "priced": report["priced_calls"],
        "cost": report["cost_usd"],
        "known": report["known_cost_usd"],
        "rows": [[r["id"], r["status"], r.get("line"), r.get("support", {}).get("line")] for r in rows],
    }
    print("OBSERVATION " + json.dumps(safe, separators=(",", ":")), flush=True)
    with Path(os.environ["GITHUB_STEP_SUMMARY"]).open("a", encoding="utf-8") as file:
        file.write("## " + label + "\n\n" + review.markdown(report) + "\n")
    if any(r["status"] == "error" and "OpenRouter" in r.get("reason", "") for r in rows):
        raise SystemExit("Incomplete review")
    return [r["status"] for r in rows]


if live:
    needed = 2 * len(plan.items) + len(contrast.items)
    if needed > Limits.from_env().max_calls:
        raise SystemExit("Review quota insufficient")
r1 = probe(plan, "Original 1")
r2 = probe(plan, "Original 2")
r3 = probe(contrast, "Reversed")
if live and (r1 != ["ok", "ok", "ok", "conflict"] or r2 != r1 or r3 != ["conflict", "conflict", "ok"]):
    raise SystemExit("Check unexpected statuses in the summary")
