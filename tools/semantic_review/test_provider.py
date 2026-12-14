"""No network or real credentials. Check the boundary used by the review command."""

import json
import unittest
from dataclasses import FrozenInstanceError
from decimal import Decimal
from http.client import IncompleteRead
from unittest.mock import patch

from provider import MODEL, Completion, ProviderError, complete

KEY = "test-secret"
MESSAGES = [{"role": "user", "content": "пример входа"}]
LIMIT = 128 * 1024


def envelope(content, reason="stop"):
    return json.dumps(
        {"choices": [{"message": {"content": content}, "finish_reason": reason}]},
        ensure_ascii=False,
    ).encode()


def billed(body: bytes, cost: bytes) -> bytes:
    # Keep numeric tokens exact, including values outside binary float range.
    return b'{"usage":{"cost":' + cost + b"}," + body[1:]


class ProviderTests(unittest.TestCase):
    def setUp(self):
        mocked = patch("provider.HTTPSConnection")
        self.connect = mocked.start()
        self.addCleanup(mocked.stop)
        self.client = self.connect.return_value
        self.response = self.client.getresponse.return_value
        self.response.status = 200
        self.response.read.return_value = envelope("проверено")

    def request(self):
        return complete(MESSAGES, key=KEY, max_tokens=731)

    def fail_safely(self, expected_cost=None):
        with self.assertRaises(ProviderError) as error:
            self.request()
        for marker in (KEY, "пример входа", "remote-data"):
            self.assertNotIn(marker, str(error.exception))
        self.assertEqual(error.exception.cost, expected_cost)

    def test_single_fixed_post_and_bounded_content(self):
        result = self.request()
        self.assertEqual(result, Completion("проверено"))
        with self.assertRaises(FrozenInstanceError):
            result.content = "changed"
        self.connect.assert_called_once_with("openrouter.ai", timeout=60)
        self.client.request.assert_called_once()
        call = self.client.request.call_args
        self.assertEqual(call.args, ("POST", "/api/v1/chat/completions"))
        self.assertEqual(call.kwargs["headers"]["Authorization"], f"Bearer {KEY}")
        self.assertEqual(call.kwargs["headers"]["Content-Type"], "application/json")
        body = call.kwargs["body"]
        self.assertNotIn(KEY.encode(), body)
        self.assertEqual(MODEL, "~deepseek/deepseek-flash-latest")
        self.assertEqual(
            json.loads(body),
            {
                "model": MODEL,
                "messages": MESSAGES,
                "max_tokens": 731,
                "temperature": 0,
                "response_format": {"type": "json_object"},
                "reasoning": {"enabled": False},
                "provider": {"allow_fallbacks": False},
            },
        )
        self.response.read.assert_called_once_with(LIMIT + 1)
        self.client.close.assert_called_once()

    def test_exact_cost_only_from_provider_usage(self):
        content = '{"status":"ok","usage":{"cost":999}}'
        for token in (b"0", b"-0.0", b"2", b"3e-18", b"999999.123456789012345678"):
            with self.subTest(token=token):
                self.response.read.return_value = billed(envelope(content), token)
                result = self.request()
                self.assertEqual(result.content, content)
                self.assertIsInstance(result.cost, Decimal)
                self.assertEqual(result.cost, Decimal(token.decode()))
                self.assertFalse(result.cost.is_signed())

        self.response.read.return_value = b'{"cost":999,"usage":null,' + envelope(content)[1:]
        self.assertIsNone(self.request().cost)

    def test_bad_cost_does_not_discard_review(self):
        for token in (
            b"null",
            b"true",
            b"false",
            b'"0.001"',
            b"[]",
            b"{}",
            b"-0.0001",
            b"NaN",
            b"Infinity",
            b"-Infinity",
            b"1000000",
            b"1e-19",
            b"1e99999",
            b"0e99999",
            b"0e-99999",
            b"1e999999999999999999999",
            b"1" * 5000,
        ):
            with self.subTest(token=token[:32]):
                self.response.read.return_value = billed(envelope("проверено"), token)
                self.assertEqual(self.request(), Completion("проверено"))

    def test_rejected_review_retains_known_cost(self):
        for body in (
            b'{"error":"remote-data"}',
            b'{"choices":[]}',
            envelope(None),
            envelope(" "),
            envelope(f"remote-data {KEY}"),
            envelope("remote-data", "length"),
        ):
            with self.subTest(body=body):
                self.response.read.return_value = billed(body, b"0.00000891")
                self.fail_safely(Decimal("0.00000891"))

    def test_invalid_key_never_sent(self):
        for key in ("", " ", "line\r\ninjection", "key value", "не-ASCII"):
            with self.subTest(key=key), self.assertRaises(ProviderError):
                complete(MESSAGES, key=key, max_tokens=731)
        self.connect.assert_not_called()

    def test_redirect_rate_limit_and_http_failure_never_follow_or_retry(self):
        for status in (301, 307, 401, 402, 429, 503):
            with self.subTest(status=status):
                self.connect.reset_mock()
                self.response.status = status
                self.response.reason = KEY
                self.fail_safely()
                self.client.request.assert_called_once()
                self.response.read.assert_not_called()
                self.client.close.assert_called_once()

    def test_transport_failure_never_retries(self):
        for exc in (TimeoutError(KEY), OSError(KEY), IncompleteRead(b"remote-data")):
            with self.subTest(error=type(exc)):
                self.connect.reset_mock()
                self.response.read.side_effect = exc
                self.fail_safely()
                self.client.request.assert_called_once()
                self.client.close.assert_called_once()

    def test_malformed_empty_incomplete_and_oversize_responses(self):
        for body in (
            b"\xff",
            b"remote-data",
            b"{}",
            b'{"error":"remote-data"}',
            b'{"choices":[]}',
            envelope(None),
            envelope(f"remote-data {KEY}"),
            envelope("remote-data").replace(b'"choices"', b'"error": {"code": 500}, "choices"'),
            envelope([]),
            envelope("  "),
            envelope("remote-data", "length"),
            envelope("remote-data", "error"),
            envelope("remote-data", "content_filter"),
            envelope("remote-data").ljust(LIMIT + 1),
        ):
            with self.subTest(size=len(body)):
                self.response.read.return_value = body
                self.fail_safely()
