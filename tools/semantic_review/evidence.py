"""Build bounded review inputs exclusively from Git blobs. Never run or import the PR tree."""

import difflib
import json
import os
import re
import subprocess
import sys
from dataclasses import dataclass
from io import BytesIO
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "flows"))
from anchors import parse_ref
from sync import parse_graphs

GRAPH = "docs/flows/graph/"
SUFFIXES = (".cs", ".razor", ".js", ".mjs", ".ts", ".tsx")
SHA = re.compile("[0-9a-f]{40}")


def git(root, *args, data=b""):
    env = {
        k: v for k, v in os.environ.items() if k not in ("GITHUB_TOKEN", "OPENROUTER_API_KEY", "GH_TOKEN")
    }
    try:
        return subprocess.check_output(
            ["git", "-C", str(root), *args], input=data, stderr=subprocess.PIPE, timeout=60, env=env
        )
    except (subprocess.SubprocessError, OSError):
        raise ValueError("Git не смог прочитать нужную ревизию.") from None


def revision(root, ref):
    sha = git(root, "rev-parse", "--verify", "--end-of-options", ref + "^{commit}").decode().strip()
    if not SHA.fullmatch(sha):
        raise ValueError("Ожидался SHA коммита.")
    return sha


def merge_revision(root, ref, base, head):
    sha = revision(root, ref)
    parents = git(root, "rev-list", "--parents", "-n1", sha).decode().split()
    if parents != [sha, base, head]:
        raise ValueError("Слияние не соответствует проверяемому PR.")
    return sha


def _tree(root, sha):
    raw = git(root, "ls-tree", "-rlz", sha, "--", GRAPH, "src", "tests", "tools")
    entries = {}
    for entry in raw.split(b"\0"):
        if not entry:
            continue
        header, name = entry.split(b"\t", 1)
        mode, _, oid, size = header.split()
        path = name.decode("utf8")
        if path.startswith(GRAPH) or path.endswith(SUFFIXES):
            if mode not in (b"100644", b"100755"):
                raise ValueError("Карта может читать только обычные файлы.")
            entries[path] = (oid, int(size))
    return entries


def _blobs(root, tree, paths, single_limit):
    if not paths <= tree.keys() or len(paths) > 500:
        raise ValueError("Файл не найден или превышено число файлов.")
    sizes = [tree[p][1] for p in paths]
    if sum(sizes) > 20_000_000 or max(sizes, default=0) > single_limit:
        raise ValueError("Слишком большой объём входных данных.")
    request = b"".join(tree[p][0] + b"\n" for p in paths)
    stream = BytesIO(git(root, "cat-file", "--batch", data=request))
    for path in paths:
        oid, size = tree[path]
        if stream.readline().split() != [oid, b"blob", str(size).encode()]:
            raise ValueError("Ожидался blob Git.")
        content = stream.read(size).decode("utf-8-sig")
        if stream.read(1) != b"\n":
            raise ValueError("Неполный blob Git.")
        yield path, content


def _span(ref):
    external, path, start, end = parse_ref(ref)
    if external or path.startswith("config/") or not path.endswith(SUFFIXES):
        return None
    return path, start, end


def _excerpt(files, ref):
    if not (span := _span(ref)):
        return {}
    path, start, end = span
    lines = files[path]
    if end > len(lines):
        raise ValueError("Ссылка за пределами исходника.")
    if end - start > 500 or sum(len(s) for s in lines[start:end]) > 65536:
        raise ValueError("Слишком большой диапазон.")
    return dict(enumerate(lines[start:end], start + 1))


@dataclass
class Step:
    id: str
    document: str
    claims: dict
    source: str
    code: dict
    tests: list

    def evidence_fingerprint(self):
        return (
            self.source.split(":")[0] if self.code else self.source,
            list(self.code.values()),
            [(t["label"], t["source"].split(":")[0], list(t["lines"].values())) for t in self.tests],
        )

    def fingerprint(self):
        return (self.claims, *self.evidence_fingerprint())


def _snapshot(root, tree):
    paths = {p for p in tree if re.fullmatch(GRAPH + r"[a-z][a-z0-9-]*-[0-9]+\.json", p)}
    groups = parse_graphs((Path(p), json.loads(body)) for p, body in _blobs(root, tree, paths, 8192))
    refs = {
        item["source"]
        for parts in groups.values()
        for part in parts
        for item in part["edges"] + part.get("tests", [])
    }
    sources = {span[0] for ref in refs if (span := _span(ref))}
    files = {path: text.splitlines() for path, text in _blobs(root, tree, sources, 2_000_000)}
    steps, manual = {}, {}
    for name, parts in groups.items():
        first = parts[0]
        brief = {
            key: first[key]
            for key in ("title", "lead", "owner", "input", "output", "invariant", "error", "interfaces")
        }
        extra = parts[-1].get("evidence", []) + [t for t in parts[-1]["tests"] if not _span(t["source"])]
        if extra:
            manual[f"{name}/evidence"] = extra
        tests = [
            {"source": t["source"], "label": t["label"], "lines": _excerpt(files, t["source"])}
            for t in parts[-1]["tests"]
            if _span(t["source"])
        ]
        for part in parts:
            doc = f"{GRAPH}{name}-{part['part']}.json"
            for edge in part["edges"]:
                key = f"{name}/{edge['step']:02}"
                if key in steps or len(steps) >= 1500:
                    raise ValueError("Повтор шага или слишком много шагов.")
                claims = {
                    **brief,
                    "notes": parts[-1]["notes"],
                    **{k: edge[k] for k in ("kind", "label", "description", "contract")},
                    "from": first["nodes"][edge["from"]],
                    "to": first["nodes"][edge["to"]],
                }
                steps[key] = Step(key, doc, claims, edge["source"], _excerpt(files, edge["source"]), tests)
    return steps, files, manual


def _changed_fields(current, previous):
    return {k: v for k, v in current.items() if k not in previous or v != previous[k]}


def _claim_difference(current, previous):
    """Compare node properties by key and lists of strings by value, ignoring position."""
    result = {}
    for key, value in _changed_fields(current, previous).items():
        old = previous.get(key)
        if isinstance(value, dict) and isinstance(old, dict):
            value = _claim_difference(value, old)
        elif isinstance(value, list) and isinstance(old, list):
            value = [text for text in value if text not in old]
        if value or key not in previous:
            result[key] = value
    return result


def _edited_claims(current, previous):
    added = _claim_difference(current, previous)
    if any(added.values()):
        return added
    # A pure reorder or deletion has no new text. Prefer the remaining affected fields.
    remaining = _changed_fields(current, previous)
    return remaining if any(remaining.values()) else current


@dataclass
class Change(Step):
    previous: Step | None

    def _claim_scope(self) -> tuple[dict, bool]:
        before = self.previous
        if (
            before
            and self.claims != before.claims
            and self.evidence_fingerprint() == before.evidence_fingerprint()
        ):
            return _edited_claims(self.claims, before.claims), True
        return self.claims, False

    def review_scope(self) -> tuple[dict, list[str]]:
        """Only these claims and test labels can support a finding."""
        claims, claims_only = self._claim_scope()
        return claims, [] if claims_only else [t["label"] for t in self.tests]

    def payload(self):
        before = self.previous
        claims, claims_only = self._claim_scope()
        context = _claim_difference(self.claims, claims)
        previous_claims = _changed_fields(before.claims, self.claims) if before else {}
        diff = (
            difflib.unified_diff(
                list(before.code.values()),
                list(self.code.values()),
                fromfile="base",
                tofile="PR",
                lineterm="",
            )
            if before
            else []
        )
        return {
            "id": self.id,
            "claims": claims,
            "claims_only": claims_only,
            "context": context,
            "source": self.source,
            "lines": self.code,
            "code_diff": list(diff),
            "tests": self.tests,
            "previous_claims": _claim_difference(previous_claims, context),
        }


@dataclass
class Plan:
    base: str
    head: str
    items: list[Change]
    skipped: list[str]
    outside: list[str]


def _remaining(files, steps, selected, paths):
    """Only subtract ranges that were actually included, never a whole related file."""
    covered = {}
    for key in selected & steps.keys():
        step = steps[key]
        for ref, lines in [(step.source, step.code), *((t["source"], t["lines"]) for t in step.tests)]:
            path = ref.split(":")[0]
            if path in paths:
                covered.setdefault(path, set()).update(lines)
    return {p: [s for n, s in enumerate(files[p], 1) if n not in seen] for p, seen in covered.items()}


def collect(root, base, head):
    base, head = revision(root, base), revision(root, head)
    left, right = _tree(root, base), _tree(root, head)
    old, before, previous_extra = _snapshot(root, left)
    new, after, extra = _snapshot(root, right)
    skipped = sorted(old.keys() - new.keys())
    skipped.extend(
        sorted(k for k in previous_extra.keys() | extra.keys() if previous_extra.get(k) != extra.get(k))
    )
    outside = {
        p for p in left.keys() | right.keys() if p.endswith(SUFFIXES) and left.get(p) != right.get(p)
    }
    direct, indirect = [], []
    for key, step in new.items():
        prev = old.get(key)
        if prev and prev.fingerprint() == step.fingerprint():
            continue
        if not step.code:
            skipped.append(key)
            continue
        change = Change(**vars(step), previous=prev)
        explicit = not prev or any(
            prev.claims[k] != step.claims[k] for k in ("label", "description", "contract")
        )
        changed = not prev or list(prev.code.values()) != list(step.code.values())
        (direct if explicit or changed else indirect).append(change)
    items = direct + indirect
    selected = {i.id for i in items}
    prior = _remaining(before, old, selected, outside)
    current = _remaining(after, new, selected, outside)
    outside = [p for p in outside if p not in current or current[p] != prior.get(p, [])]
    return Plan(base, head, items, skipped, sorted(outside))
