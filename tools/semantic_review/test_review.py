"""Contract of the reviewer. No model or GitHub credentials required."""

import json
import unittest
from decimal import Decimal
from unittest.mock import Mock

from evidence import Change, Plan
from limits import Limits
from provider import Completion, ProviderError
from review import evaluate, markdown

KEY = "do-not-publish-this"
CONFLICT = {
    "status": "conflict",
    "claim": "После первых данных запрос повторяется",
    "line": 51,
    "quote": "!yieldedAny",
    "reason": "Условие исключает повтор после выдачи фрагмента.",
}


def plan(count=1):
    items = [
        Change(
            f"retry/{i + 1:02}",
            "docs/flows/graph/retry-1.json",
            {"description": CONFLICT["claim"] + "."},
            "src/Core/Retry.cs:50-51",
            {50: "catch (Exception error) when (", 51: "  !yieldedAny && retryable)"},
            [],
            None,
        )
        for i in range(count)
    ]
    return Plan("b" * 40, "a" * 40, items, [], [])


def answer(data):
    return Mock(return_value=Completion(json.dumps(data, ensure_ascii=False)))


class VerdictTests(unittest.TestCase):
    def test_exact_claim_and_line_are_required(self):
        for patch in (
            {"line": True},
            {"line": 50},
            {"line": 999},
            {"line": "51"},
            {"quote": "yieldedNone"},
            {"quote": ""},
            {"claim": "фантазия"},
            {"status": "ok"},
            {"reason": ""},
        ):
            with self.subTest(patch=patch):
                results = evaluate(plan(), key=KEY, send=answer({**CONFLICT, **patch}))
                self.assertEqual(results["results"][0]["status"], "error")
                self.assertFalse(results["complete"])
                self.assertNotIn("фантазия", str(results))

    def test_verified_finding_with_fixed_links(self):
        send = answer(CONFLICT)
        result = evaluate(plan(), key=KEY, send=send)
        self.assertTrue(result["complete"])
        self.assertEqual(result["results"][0]["status"], "conflict")
        messages = send.call_args.args[0]
        self.assertEqual([x["role"] for x in messages], ["system", "user"])
        self.assertNotIn(KEY, str(messages))
        text = markdown(result, "owner/repo")
        for part in (
            "src/Core/Retry.cs#L51",
            "graph/retry-1.json",
            "retry/01",
            "исключает повтор",
            "!yieldedAny",
        ):
            self.assertIn(part, text)
        self.assertNotIn(KEY, text)

    def test_unavailable_preview_error_and_uncertainty_are_distinct(self):
        send = Mock(side_effect=ProviderError("OpenRouter HTTP 429"))
        for key, preview in (("", False), (KEY, True)):
            result = evaluate(plan(), key=key, preview=preview, send=send)
            self.assertFalse(result["complete"])
            self.assertNotIn("противоречий не найдено", markdown(result).lower())
        send.assert_not_called()
        result = evaluate(plan(3), key=KEY, send=send)
        self.assertEqual(send.call_count, 1)
        self.assertFalse(result["complete"])
        self.assertIn("429", markdown(result))
        result = evaluate(plan(), key=KEY, send=answer({"status": "uncertain", "reason": "Нет реализации."}))
        self.assertIn("Нет реализации", markdown(result))
        self.assertEqual(result["results"][0]["status"], "uncertain")
        self.assertFalse(result["complete"])

    def test_empty_and_large_changes_and_over_budget(self):
        send = answer({"status": "ok"})
        self.assertEqual(evaluate(plan(0), key=KEY, send=send)["calls"], 0)
        huge = plan()
        huge.items[0].claims["notes"] = ["я" * 65536]
        self.assertFalse(evaluate(huge, key=KEY, send=send)["complete"])
        send.assert_not_called()
        result = evaluate(plan(6), key=KEY, send=send, limits=Limits(max_calls=3))
        self.assertEqual(send.call_count, 3)
        self.assertEqual(result["calls"], 3)
        self.assertEqual(len(result["results"]), 6)
        self.assertIn("3/6", markdown(result))
        self.assertFalse(result["complete"])

    def test_default_budget_includes_large_utf8_samples_and_32_calls(self):
        sample = plan(33)
        sample.items[0].claims["notes"] = ["я" * 20000]
        send = answer({"status": "ok"})
        report = evaluate(sample, key=KEY, send=send)
        self.assertEqual(send.call_count, 32)
        self.assertEqual(report["results"][0]["status"], "ok")
        self.assertEqual(report["results"][-1]["status"], "skipped")
        self.assertEqual(send.call_args.kwargs["max_tokens"], 2200)

    def test_preview_obeys_byte_limit_and_quota_without_charging(self):
        sample = plan(3)
        sample.items[0].claims["notes"] = ["я" * 10000]
        send = answer({"status": "ok"})
        limits = Limits(max_calls=1, max_bytes=15000, max_tokens=410)
        preview = evaluate(sample, preview=True, limits=limits, send=send)
        send.assert_not_called()
        self.assertEqual(preview["calls"], 0)
        self.assertEqual(preview["cost_usd"], "0")
        self.assertEqual(preview["planned_calls"], 1)
        self.assertIn("Планируется запросов — 1", markdown(preview))
        rows = preview["results"]
        self.assertIn("пакет", rows[0]["reason"])
        self.assertTrue(rows[1]["selected"])
        self.assertIn("лимит", rows[2]["reason"])
        report = evaluate(sample, key=KEY, limits=limits, send=send)
        self.assertEqual(report["calls"], 1)
        self.assertEqual(send.call_args.kwargs["max_tokens"], 410)
        self.assertEqual(report["results"][1]["status"], "ok")

    def test_decimal_cost_includes_billed_rejected_verdict_and_error(self):
        send = Mock(
            side_effect=[
                Completion('{"status":"ok"}', Decimal("0.00000001")),
                Completion('{"status":"ok","cost":777}', Decimal("0.00000002")),
                ProviderError("stopped", cost=Decimal("0.00001")),
            ]
        )
        result = evaluate(plan(5), key=KEY, send=send)
        self.assertEqual(result["calls"], 3)
        self.assertEqual(result["priced_calls"], 3)
        self.assertEqual(result["cost_usd"], "0.00001003")
        self.assertEqual(result["results"][1]["status"], "error")
        self.assertIn("0.00001003 USD", markdown(result))
        self.assertNotIn("777", json.dumps(result))

    def test_missing_prices_are_never_reported_as_free(self):
        ok = '{"status":"ok"}'
        for values in ([None, None], [Decimal("0.1"), None], [Decimal(0), Decimal(0)]):
            with self.subTest(values=values):
                send = Mock(side_effect=[Completion(ok, val) for val in values])
                result = evaluate(plan(2), key=KEY, send=send)
                self.assertEqual(result["priced_calls"], 2 - values.count(None))
                self.assertTrue(result["complete"])
                if None in values:
                    self.assertIsNone(result["cost_usd"])
                    self.assertIn("непол", markdown(result).lower())
                    if values[0] is not None:
                        self.assertIn("0.1 USD", markdown(result))
                    else:
                        self.assertNotIn("0 USD", markdown(result))
                else:
                    self.assertEqual(result["cost_usd"], "0")

    def test_last_conflict_stays_visible_on_large_reviews(self):
        send = Mock(side_effect=[Completion('{"status":"ok"}')] * 31 + [Completion(json.dumps(CONFLICT))])
        result = evaluate(plan(32), key=KEY, send=send)
        self.assertIn("retry/32", markdown(result))
        self.assertIn("!yieldedAny", markdown(result))

    def test_action_summary_keeps_all_conflicts_after_short_comment(self):
        report = evaluate(plan(32), key=KEY, send=answer(CONFLICT))
        self.assertIn("retry/32", markdown(report, "owner/repo"))
        short = markdown(report, "owner/repo", brief=True)
        self.assertNotIn("retry/13", short)
        self.assertIn("сводке Actions", short)
        self.assertIn("20", short)

    def test_malformed_and_adversarial_content(self):
        bad = Mock(return_value=Completion("<b>token</b>"))
        result = evaluate(plan(), key=KEY, send=bad)
        self.assertFalse(result["complete"])
        self.assertNotIn("<b>", markdown(result))
        for value in ("```\n@everyone", "@user ![pic](https://example.org) <script>", KEY):
            result = evaluate(plan(), key=KEY, send=answer({**CONFLICT, "reason": value}))
            text = markdown(result)
            self.assertNotIn(value, text)
            self.assertNotIn("@user", text)

    def test_duplicate_status_cannot_turn_a_conflict_into_success(self):
        bad = Mock(return_value=Completion('{"status":"conflict","status":"ok"}'))
        result = evaluate(plan(), key=KEY, send=bad)
        self.assertEqual(result["results"][0]["status"], "error")

    def test_no_secret_like_source_in_request(self):
        send = answer({"status": "ok"})
        sample = plan()
        sample.items[0].code[51] = "sk-or-v1-" + "0" * 64
        result = evaluate(sample, key=KEY, send=send)
        send.assert_not_called()
        self.assertNotIn("sk-or-v1", str(result))
        self.assertFalse(result["complete"])
