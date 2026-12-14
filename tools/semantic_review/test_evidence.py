"""Read the same Git objects a fork review sees, without checking out its tree."""

import json
import subprocess
import tempfile
import unittest
from dataclasses import replace
from pathlib import Path

from evidence import Change, Step, collect, merge_revision

SOURCE = "src/Core/Retry.cs"
TEST = "tests/RetryTests.cs"
GRAPH = "docs/flows/graph/retry-1.json"


def scenario():
    return {
        "flow": "retry",
        "slug": "retry-policy",
        "order": 1,
        "part": 1,
        "group": "LLM",
        "title": "Повтор",
        "lead": "При ошибке до выдачи данных",
        "input": "запрос",
        "output": "фрагменты",
        "invariant": "без дублей",
        "error": "передать выше",
        "owner": "клиент",
        "related": [],
        "interfaces": ["IClient"],
        "nodes": {"A": {"name": "Клиент", "type": "Client", "kind": "core"}},
        "edges": [
            {
                "step": 1,
                "label": "Повтор запроса",
                "contract": "Retry()",
                "from": "A",
                "to": "A",
                "kind": "error",
                "description": "Повтор возможен только до первых данных.",
                "source": SOURCE + ":2-3",
            }
        ],
        "notes": ["Проверить отмену"],
        "tests": [{"label": "Только одна попытка.", "source": TEST + ":1"}],
    }


class ScopeTests(unittest.TestCase):
    def setUp(self):
        self.test = {"label": "Одна попытка", "source": TEST + ":1", "lines": {1: "Assert.Single(calls);"}}
        self.base = Step(
            "retry/01",
            GRAPH,
            {"description": "Исходное описание", "notes": ["Отмена"]},
            SOURCE + ":2",
            {2: "Retry();"},
            [self.test],
        )
        self.change = Change(**vars(self.base), previous=self.base)
        self.change.claims = {**self.base.claims, "description": "Новое описание"}

    def test_only_edited_claims_are_targets_even_when_the_ranges_move(self):
        moved = replace(
            self.change,
            source=SOURCE + ":3",
            code={3: "Retry();"},
            tests=[{**self.test, "source": TEST + ":4", "lines": {4: "Assert.Single(calls);"}}],
        )
        payload = moved.payload()
        self.assertEqual(payload["claims"], {"description": "Новое описание"})
        self.assertEqual(moved.review_scope(), (payload["claims"], []))
        self.assertIs(payload["claims_only"], True)
        self.assertEqual(payload["context"], {"notes": ["Отмена"]})
        self.assertEqual(payload["previous_claims"], {"description": "Исходное описание"})
        self.assertEqual(payload["tests"], moved.tests)
        self.assertEqual(payload["lines"], moved.code)
        self.assertEqual(payload["code_diff"], [])

    def test_all_claims_changed_and_new_fields_still_exclude_test_labels(self):
        claims = {"description": "Новое описание", "notes": ["Повтор"], "owner": "Клиент"}
        change = replace(self.change, claims=claims)
        self.assertEqual(change.review_scope(), (claims, []))
        payload = change.payload()
        self.assertIs(payload["claims_only"], True)
        self.assertEqual(payload["context"], {})
        self.assertEqual(payload["previous_claims"], self.base.claims)

    def test_only_new_list_entries_and_edited_node_properties_are_targets(self):
        before = {
            "notes": ["Отмена", "Повтор"],
            "interfaces": ["IClient"],
            "from": {"name": "Клиент", "type": "Client"},
            "to": {"name": "Сервер", "type": "Server"},
        }
        after = {
            "notes": ["Повтор", "Таймаут", "Отмена"],
            "interfaces": ["IClient", "ITimer"],
            "from": {"name": "Таймер", "type": "Client"},
            "to": {"name": "Сервер", "type": "Remote"},
        }
        change = replace(self.change, claims=after, previous=replace(self.base, claims=before))
        targets = {
            "notes": ["Таймаут"],
            "interfaces": ["ITimer"],
            "from": {"name": "Таймер"},
            "to": {"type": "Remote"},
        }
        self.assertEqual(change.review_scope(), (targets, []))
        payload = change.payload()
        self.assertEqual(payload["claims"], targets)
        self.assertEqual(
            payload["context"],
            {
                "notes": ["Повтор", "Отмена"],
                "interfaces": ["IClient"],
                "from": {"type": "Client"},
                "to": {"name": "Сервер"},
            },
        )
        self.assertEqual(payload["previous_claims"], {"from": {"name": "Клиент"}, "to": {"type": "Server"}})

    def test_reorder_or_removal_without_new_text_has_no_review_targets(self):
        before = replace(self.base, claims={"notes": ["Отмена", "Повтор"], "owner": "Клиент"})
        for notes in (["Повтор", "Отмена"], ["Повтор"], []):
            with self.subTest(notes=notes):
                claims = {**before.claims, "notes": notes}
                change = replace(self.change, claims=claims, previous=before)
                self.assertEqual(change.review_scope(), ({}, []))
                payload = change.payload()
                self.assertIs(payload["claims_only"], True)
                self.assertEqual(payload["claims"], {})
                self.assertEqual(payload["context"], claims)

    def test_new_steps_and_changes_to_evidence_keep_the_full_scope(self):
        for patch in (
            {"previous": None},
            {"code": {2: "Cancel();"}},
            {"source": "src/Other.cs:2"},
            {"tests": [{**self.test, "label": "Две попытки"}]},
            {"tests": [{**self.test, "source": "tests/Other.cs:1"}]},
            {"tests": [{**self.test, "lines": {1: "Assert.Empty(calls);"}}]},
            {"tests": []},
        ):
            with self.subTest(patch=patch):
                change = replace(self.change, **patch)
                labels = [test["label"] for test in change.tests]
                self.assertEqual(change.review_scope(), (change.claims, labels))
                payload = change.payload()
                self.assertIs(payload["claims_only"], False)
                self.assertEqual(payload["claims"], change.claims)
                self.assertEqual(payload["context"], {})
                self.assertEqual(payload["tests"], change.tests)


class Repo(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.git("init", "-q")
        self.git("config", "core.autocrlf", "false")
        self.write(SOURCE, "// header\nif (!yieldedAny)\n    Retry();\n// outside")
        self.write(TEST, "Assert.Equal(1, count);")
        self.doc = scenario()
        self.base = self.commit()

    def git(self, *args):
        return (
            subprocess.check_output(
                [
                    "git",
                    "-C",
                    str(self.root),
                    "-c",
                    "user.name=Tests",
                    "-c",
                    "user.email=tests@example.org",
                    "-c",
                    "commit.gpgsign=false",
                    *args,
                ],
                stderr=subprocess.PIPE,
            )
            .decode()
            .strip()
        )

    def write(self, name, data):
        file = self.root / name
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(data, "utf8", newline="\n")

    def commit(self):
        self.write(GRAPH, json.dumps(self.doc, ensure_ascii=False))
        self.git("add", ".")
        self.git("commit", "-qm", "example")
        return self.git("rev-parse", "HEAD")

    def change(self):
        return collect(self.root, self.base, self.commit())


class EvidenceTests(Repo):
    def test_inverted_condition_in_git_object_with_unrelated_dirty_checkout(self):
        self.write(SOURCE, "header\nif (yieldedAny)\n    Retry();\n// outside")
        head = self.commit()
        self.write(SOURCE, "PRIVATE WORKING FILE")
        self.write(GRAPH, "broken")
        plan = collect(self.root, self.base, head)
        (item,) = plan.items
        self.assertEqual(item.id, "retry/01")
        self.assertEqual(item.code[2], "if (yieldedAny)")
        data = json.dumps(item.payload(), ensure_ascii=False)
        self.assertIn("!yieldedAny", data)
        self.assertIn("Assert.Equal(1, count)", data)
        self.assertNotIn("PRIVATE", data)
        self.assertNotIn("outside", data)
        self.assertEqual(self.git("rev-parse", "HEAD"), head)

    def test_doc_only_and_test_only_changes(self):
        self.doc["edges"][0]["description"] = "После выдачи данных запрос повторяется."
        changed = self.change()
        (item,) = changed.items
        self.assertEqual(item.review_scope(), ({"description": self.doc["edges"][0]["description"]}, []))
        self.base = changed.head
        self.write(TEST, "Assert.Equal(2, count);")
        changed = self.change()
        (item,) = changed.items
        self.assertEqual(item.review_scope(), (item.claims, [self.doc["tests"][0]["label"]]))
        self.assertIn("Assert.Equal(2", str(item.payload()))
        self.base = changed.head
        self.doc["invariant"] = "Возможны дубли."
        (item,) = self.change().items
        self.assertEqual(item.review_scope(), ({"invariant": "Возможны дубли."}, []))

    def test_removal_without_new_text_keeps_the_step_in_the_plan(self):
        self.doc["interfaces"] = []
        (item,) = self.change().items
        self.assertEqual(item.id, "retry/01")
        self.assertEqual(item.review_scope(), ({}, []))
        self.assertIs(item.payload()["claims_only"], True)

    def test_unchanged_range_moved_and_outside_source(self):
        self.write(SOURCE, "// new line\n\nif (!yieldedAny)\n    Retry();")
        self.doc["edges"][0]["source"] = SOURCE + ":3-4"
        self.write("src/Other.cs", "other")
        plan = self.change()
        self.assertFalse(plan.items)
        self.assertIn("src/Other.cs", plan.outside)

    def test_no_external_or_config_and_reject_traversal(self):
        for ref in ("@src/Foo.cs:1", "config/profiles/a.json:1"):
            self.doc["edges"][0]["source"] = ref
            plan = self.change()
            self.assertFalse(plan.items)
            self.assertTrue(plan.skipped)
        for ref in ("src/../file.cs:1", "src/Core/Retry.cs:1-999", "tests/Missing.cs:1"):
            self.doc["edges"][0]["source"] = ref
            with self.assertRaises(ValueError):
                self.change()

    def test_track_changes_outside_cited_code_and_test_in_same_file(self):
        self.write(SOURCE, "// header\nif (yieldedAny)\n    Retry();\n// unrelated")
        self.write(TEST, "Assert.Equal(1, count);\nDoOtherThings();")
        plan = self.change()
        self.assertEqual(set(plan.outside), {SOURCE, TEST})
        self.assertEqual(len(plan.items), 1)

    def test_external_tests_and_extra_evidence_are_marked_for_manual_review(self):
        self.doc["evidence"] = ["src/Core/Retry.cs:1"]
        self.doc["tests"].append({"label": "external", "source": "@tests/External.cs:1-4"})
        plan = self.change()
        self.assertTrue(plan.skipped)
        self.assertNotIn("External.cs", str([i.payload() for i in plan.items]))

    def test_stale_merge_and_forged_refs(self):
        self.write(SOURCE, "// header\nreturn;\n// end")
        head = self.commit()
        merge = self.git("commit-tree", "HEAD^{tree}", "-p", self.base, "-p", head, "-m", "test")
        self.assertEqual(merge_revision(self.root, merge, self.base, head), merge)
        for wrong in (head, self.base, "--help"):
            with self.assertRaises(ValueError):
                merge_revision(self.root, wrong, self.base, head)
        with self.assertRaises(ValueError):
            merge_revision(self.root, merge, head, self.base)
