"""Replay a fixed, public comparison from the fork. Never accept arbitrary refs or comments."""

import json
import os
import sys
from dataclasses import replace
from pathlib import Path

sys.path.insert(0, str(Path.cwd() / "tools/semantic_review"))
import evidence
import provider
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


QWEN = "qwen/qwen4-35b-a3b"
DEEPSEEK = "deepseek/deepseek-v4.1-flash-1214"
ROUTES = {
    QWEN: {QWEN, QWEN + "-20261203"},
    DEEPSEEK: {DEEPSEEK, "deepseek/deepseek-v4.1-flash-20261214"},
}
if provider.MODEL != QWEN:
    raise SystemExit("Unexpected default model")
post = provider._post
seen = []
markers = []
guard = review._verdict


def trace(raw, item, key):
    try:
        return guard(raw, item, key)
    except (TypeError, KeyError, ValueError, RecursionError):
        markers.append("rejected")
        try:
            row = json.loads(raw)
            if isinstance(row, dict):
                markers.extend([k for k in ("claim","reason","line","support","quote","basis","status") if k in row])
                markers.append(len(row))
                if row.get("status") == "conflict":
                    markers.append("conflict")
                if isinstance(row.get("reason"), str):
                    markers.append(["reason_length",len(row["reason"])])
                if isinstance(row.get("claim"), str):
                    markers.append(["claim_matches", any(row["claim"] in v for v in review._texts(item.claims))])
                for entry in [row,row.get("support",{})]:
                    if isinstance(entry, dict) and isinstance(entry.get("quote"), str):
                        line = entry.get("line")
                        if type(line) is int:
                            markers.append(["line",line if line in item.code else -1,entry["quote"] in item.code.get(line,""),len(entry["quote"])])
        except (ValueError,TypeError,RecursionError):
            markers.append("parse error")
        raise


review._verdict = trace


def observe(body, credential):
    if json.loads(body)["model"] != provider.MODEL:
        raise SystemExit("Unexpected request route")
    raw = post(body, credential)
    model = json.loads(raw).get("model")
    seen.append(model if model in ROUTES[provider.MODEL] else "unconfirmed")
    return raw


provider._post = observe


def probe(p, label):
    seen.clear()
    markers.clear()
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
        "case": label, "markers": list(markers),
        "request": provider.MODEL,
        "received": list(seen),
        "reasons": [[r["id"], r["reason"]] for r in rows if r.get("reason")],
        "calls": report["calls"],
        "priced": report["priced_calls"],
        "cost": report["cost_usd"],
        "known": report["known_cost_usd"],
        "rows": [[r["id"], r["status"], r.get("line"), r.get("support", {}).get("line")] for r in rows],
    }
    print("OBSERVATION " + json.dumps(safe, separators=(",", ":")), flush=True)
    with Path(os.environ["GITHUB_STEP_SUMMARY"]).open("a", encoding="utf-8") as file:
        file.write("## " + provider.MODEL + " " + label + "\n\n" + review.markdown(report) + "\n")
    if len(seen) != len(p.items) or "unconfirmed" in seen:
        raise SystemExit("Incomplete review")
    return [r["status"] for r in rows]


fresh = replace(
    plan,
    items=[
        variant(plan.items[0], "При непустом TurnContext служебное сообщение вставляется прямо в общий список conversation, без создания копии."),
        variant(plan.items[1], "При сохранении Slots.SlotWaitTimeout получает интервал из введённого числа секунд."),
        variant(plan.items[2], "До входа в цикл счётчик serverRetries получает начальное значение 0."),
        variant(plan.items[3], "Исключение LlmHttpStatusException считается повторяемой ошибкой, если сервер ещё не прислал ни одного фрагмента."),
    ],
)
models = (DEEPSEEK, QWEN)
needed = len(models) * (2 * len(plan.items) + len(contrast.items) + len(fresh.items))
if needed > Limits.from_env().max_calls:
    raise SystemExit("Review quota insufficient")
expected = ["ok", "ok", "ok", "conflict"]
for model in models:
    provider.MODEL = review.MODEL = model
    r1 = probe(plan, "Original 1")
    r2 = probe(plan, "Original 2")
    r3 = probe(contrast, "Reversed")
    r4 = probe(fresh, "Fresh")
    if model == QWEN:
        accurate = r1 == r2 == expected and r3 == ["conflict", "conflict", "ok"]
        accurate &= r4 == ["conflict", "ok", "ok", "conflict"]
if live and not accurate:
    raise SystemExit("Check unexpected statuses in the summary")
