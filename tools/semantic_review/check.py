"""Preview a Git comparison, explicitly send it, or run the trusted GitHub review bot."""

import argparse
import json
import os
import sys
from pathlib import Path

from bot import Bot, BotError
from evidence import collect, git, merge_revision
from limits import DEFAULT_LIMITS, Limits, LimitsError
from provider import complete
from review import cost_line, evaluate, markdown


def fetch_merge(root, repo, number):
    # This fetch does not update a branch, initialize submodules or check out PR files.
    git(
        root,
        "fetch",
        "--quiet",
        "--no-tags",
        "--no-recurse-submodules",
        "--depth=2",
        f"https://github.com/{repo}.git",
        f"refs/pull/{number}/merge",
    )
    return "FETCH_HEAD"


def run_bot(root, bot, event, key, *, send=complete, limits=DEFAULT_LIMITS):
    if not key:
        return "Семантическое ревью отключено. Секрет OPENROUTER_API_KEY не задан."
    target = bot.target(event)
    if not target:
        return "Нет подходящего открытого PR или эта ревизия уже проверена."
    ref = fetch_merge(root, bot.repo, target.number)
    merged = merge_revision(root, ref, target.base, target.head)
    report = evaluate(collect(root, target.base, merged), key=key, send=send, limits=limits)
    title = f"PR #{target.number} · версия `{target.head[:8]}`\n\n"
    summary = title + markdown(report, bot.repo)
    if not target.has_comment and not any(report[k] for k in ("results", "skipped", "outside")):
        return summary
    # Do not charge a second time for the same scope when only the PR description changes.
    finished = not any(r["status"] == "error" for r in report["results"])
    try:
        posted = bot.publish(target, title + markdown(report, bot.repo, brief=True), complete=finished)
    except BotError as error:
        raise BotError(f"{title}{error}\n\n{cost_line(report)}") from error
    if not posted:
        return "Ревизия устарела или уже обработана. Комментарий не опубликован.\n\n" + cost_line(report)
    return summary


def options(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--github", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--base", help="Базовый коммит Git")
    parser.add_argument("--head", help="Проверяемый коммит Git (по умолчанию HEAD)")
    parser.add_argument("--send", action="store_true", help="Передать выбранные фрагменты в OpenRouter")
    parser.add_argument("--json", action="store_true", help="Напечатать отчёт в JSON")
    args = parser.parse_args(argv)
    if args.github:
        if args.base or args.head or args.send or args.json:
            parser.error("Нельзя смешивать локальные параметры с режимом бота.")
    elif not args.base:
        parser.error("Нужен --base.")
    return args


def main(argv):
    args = options(argv)
    root = Path.cwd()
    key = os.environ.pop("OPENROUTER_API_KEY", "")
    try:
        limits = Limits.from_env()
        if args.github:
            if os.environ.get("GITHUB_EVENT_NAME") != "workflow_run":
                raise ValueError
            bot = Bot(os.environ["GITHUB_REPOSITORY"], os.environ.pop("GITHUB_TOKEN"))
            event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes())
            with Path(os.environ["GITHUB_STEP_SUMMARY"]).open("a", encoding="utf8") as file:
                try:
                    text = run_bot(root, bot, event, key, limits=limits)
                except BotError as error:
                    file.write(str(error) + "\n")
                    raise
                file.write(text + "\n")
            return 0
        if args.send and not key:
            print("Для --send нужен OPENROUTER_API_KEY.", file=sys.stderr)
            return 2
        plan = collect(root, args.base, args.head or "HEAD")
        report = evaluate(plan, key=key, preview=not args.send, limits=limits)
        print(json.dumps(report, ensure_ascii=False, indent=2) if args.json else markdown(report))
        return 2 if any(r["status"] == "error" for r in report["results"]) else 0
    except (BotError, LimitsError) as error:
        print(error, file=sys.stderr)
    except (ValueError, KeyError, TypeError, RecursionError, AttributeError, OSError, IndexError):
        print(
            "Проверьте ревизии, актуальность PR, карту и доступ к Git. Ревью не завершено.", file=sys.stderr
        )
    return 2


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    sys.exit(main(sys.argv[1:]))
