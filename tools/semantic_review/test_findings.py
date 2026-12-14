"""Regression cases for relevance and supporting evidence. No network or provider credentials."""

import json
import unittest
from dataclasses import replace
from decimal import Decimal
from unittest.mock import Mock

from evidence import Change, Plan
from provider import Completion
from review import _messages, evaluate, markdown

UI = {
    10: "// действует немедленно, без рестарта хоста.",
    11: 'status = "Действует со следующего хода";',
}
COUNTER = {
    21: "var attempts = 0;",
    22: "while (true)",
    23: "    Run(request); // next call",
}


def run_case(description, code, number, quote, **fields):
    item = Change(
        "sample/01",
        "graph/sample.json",
        {"description": description, "invariant": "Общий инвариант"},
        "src/Worker.cs:10-23",
        code,
        [{"label": "Общая проверка", "source": "tests/Test.cs:1", "lines": {1: "Run();"}}],
        None,
    )
    item.previous = replace(item, claims={**item.claims, "description": "Старая версия"})
    reply = {
        "status": "conflict",
        "claim": description,
        "line": number,
        "quote": quote,
        "reason": "Предложенный вывод.",
    }
    reply.update(fields)
    send = Mock(return_value=Completion(json.dumps(reply), Decimal("0.0004")))
    report = evaluate(Plan("a" * 40, "b" * 40, [item], [], []), key="fixture-not-a-key", send=send)
    send.assert_called_once()
    assert report["cost_usd"] == "0.0004"
    return report


class FindingTests(unittest.TestCase):
    def test_messages_distinguish_rewording_from_an_implementation_change(self):
        item = Change(
            "sample/01",
            "graph/sample.json",
            {"owner": "shared", "description": "current"},
            "src/File.cs:1-1",
            {1: "Run();"},
            [],
            None,
        )
        item.previous = replace(item, claims={**item.claims, "description": "removed"})

        def body():
            return json.loads(_messages(item, 65536)[1]["content"])

        packet = body()
        self.assertEqual(packet["claims"], {"description": "current"})
        self.assertNotIn("removed", str(packet))
        self.assertNotIn("shared", str(packet))
        self.assertEqual(packet["lines"], {"1": "Run();"})
        item.code = {1: "Stop();"}
        full = body()
        self.assertIn("removed", str(full))
        self.assertIn("shared", str(full))
        self.assertIn("Run();", str(full["code_diff"]))

    def test_deletion_without_new_claims_stays_visible_without_spending_a_call(self):
        item = Change("a/01", "a.json", {"notes": ["old"]}, "src/a.cs:1-1", {1: "A();"}, [], None)
        item.previous = replace(item, claims={"notes": ["old", "removed"]})
        plan = Plan("a" * 40, "b" * 40, [item], [], [])
        send = Mock(return_value=Completion('{"status":"ok"}'))
        for preview in (True, False):
            with self.subTest(preview=preview):
                report = evaluate(plan, key="fixture-not-a-key", send=send, preview=preview)
                self.assertEqual(report.get("planned_calls", report["calls"]), 0)
                self.assertEqual(report["results"][0]["status"], "skipped")
                self.assertFalse(report["complete"])
                self.assertIn("вручную", markdown(report))
        send.assert_not_called()

    def test_missing_status_is_an_invalid_reply_not_a_crash(self):
        item = Change("sample/01", "graph/sample.json", {}, "src/File.cs:1-1", {}, [], None)
        send = Mock(return_value=Completion('{"reason":"missing status"}', Decimal("0.001")))
        report = evaluate(Plan("a" * 40, "b" * 40, [item], [], []), key="fixture-not-a-key", send=send)
        self.assertEqual(report["results"][0]["status"], "error")
        self.assertEqual(report["cost_usd"], "0.001")

    def test_bad_optional_fields_are_rejected_even_for_comment_or_context(self):
        for fields in ({"support": {"line": 999, "quote": "made up"}}, {"basis": "unknown"}):
            for claim in ("Выводится сообщение", "Общий инвариант"):
                with self.subTest(fields=fields, claim=claim):
                    result = run_case("Выводится сообщение", UI, 10, UI[10], claim=claim, **fields)
                    self.assertEqual(result["results"][0]["status"], "error")

    def test_ui_comment_does_not_disprove_text(self):
        result = run_case("Сообщение обещает применение со следующего хода.", UI, 10, UI[10])
        self.assertEqual(result["results"][0]["status"], "uncertain")
        self.assertFalse(result["complete"])
        self.assertNotIn("Предложенный вывод", markdown(result))
        real = run_case("Сообщение обещает перезапуск.", UI, 11, "со следующего хода")
        self.assertEqual(real["results"][0]["status"], "conflict")

    def test_initializer_alone_does_not_disprove_lifetime(self):
        result = run_case("Один счётчик на весь ход.", COUNTER, 21, "attempts = 0")
        self.assertEqual(result["results"][0]["status"], "uncertain")
        self.assertIn("противоречий **0**", markdown(result))

    def test_lifetime_contradiction_can_reference_loop_boundary(self):
        result = run_case(
            "Счётчик обнуляется при каждой попытке.",
            COUNTER,
            21,
            COUNTER[21],
            support={"line": 22, "quote": "while (true)"},
        )
        self.assertEqual(result["results"][0]["status"], "conflict")
        self.assertIn("while (true)", markdown(result))
        self.assertIn("22", markdown(result))

    def test_explicit_initial_value_can_be_disproved_directly(self):
        result = run_case(
            "Начальное значение счётчика равно 10.", COUNTER, 21, COUNTER[21], basis="initial_value"
        )
        self.assertEqual(result["results"][0]["status"], "conflict")

    def test_two_declarations_do_not_establish_a_scope_boundary(self):
        lines = {**COUNTER, 20: "DateTimeOffset? startedAt = null;"}
        result = run_case(
            "Счётчик и время относятся к одному ходу.",
            lines,
            21,
            COUNTER[21],
            support={"line": 20, "quote": lines[20]},
        )
        self.assertEqual(result["results"][0]["status"], "uncertain")

    def test_an_initial_value_tag_alone_is_not_proof(self):
        for claim in ("Один счётчик на весь ход.", "Счётчик начинается с 0."):
            with self.subTest(claim=claim):
                result = run_case(claim, COUNTER, 21, COUNTER[21], basis="initial_value")
                self.assertEqual(result["results"][0]["status"], "uncertain")

    def test_initial_value_requires_the_actual_literal_in_the_quote(self):
        for number, quote in ((22, "while"), (21, "attempts"), (21, "attempts =")):
            with self.subTest(quote=quote):
                result = run_case("Счётчик начинается с 10.", COUNTER, number, quote, basis="initial_value")
                self.assertEqual(result["results"][0]["status"], "uncertain")

    def test_typed_and_annotated_initializers_prove_a_value_but_not_its_lifetime(self):
        for line in ("var attempts = 0L;", "let attempts: number = 0;", "int attempts = 0; /* once */"):
            with self.subTest(line=line):
                code = {21: line}
                initial = run_case("Счётчик начинается с 10.", code, 21, line, basis="initial_value")
                self.assertEqual(initial["results"][0]["status"], "conflict")
                scope = run_case("Счётчик сохраняется весь ход.", code, 21, line)
                self.assertEqual(scope["results"][0]["status"], "uncertain")

    def test_support_is_checked_against_another_executable_line(self):
        for number, quote, status in (
            (22, "while (false)", "error"),
            (21, COUNTER[21], "error"),
            (True, "while (true)", "error"),
            (23, "next call", "uncertain"),
        ):
            with self.subTest(number=number):
                result = run_case(
                    "Счётчик обнуляется при каждой попытке.",
                    COUNTER,
                    21,
                    COUNTER[21],
                    support={"line": number, "quote": quote},
                )
                self.assertEqual(result["results"][0]["status"], status)

    def test_unchanged_shared_context_cannot_trigger_a_finding_on_an_edit(self):
        for text in ("Общий инвариант", "Общая проверка"):
            with self.subTest(text=text):
                result = run_case("Текст изменён.", UI, 11, UI[11], claim=text)
                self.assertEqual(result["results"][0]["status"], "uncertain")
        invalid = run_case("Текст изменён.", UI, 11, UI[11], claim="Никогда не существовало")
        self.assertEqual(invalid["results"][0]["status"], "error")
