"""Budget boundaries for local runs and GitHub Actions."""

import unittest
from dataclasses import FrozenInstanceError
from unittest.mock import patch

from limits import Limits, LimitsError

BOUNDS = (("max_calls", 64), ("max_bytes", 131072), ("max_tokens", 8192))


class LimitsTests(unittest.TestCase):
    def test_missing_and_empty_settings_use_defaults(self):
        with patch("os.environ", {}):
            self.assertEqual(Limits.from_env(), Limits(32, 65536, 2200))
        env = {"FLOW_SEMANTIC_MAX_CALLS": "", "FLOW_SEMANTIC_MAX_BYTES": "4096"}
        with patch("os.environ", env.copy()) as settings:
            self.assertEqual(Limits.from_env(), Limits(32, 4096, 2200))
            self.assertEqual(settings, env)

    def test_inclusive_bounds(self):
        for calls, size, tokens in ((1, 1, 1), (64, 131072, 8192)):
            env = {
                "FLOW_SEMANTIC_MAX_CALLS": str(calls),
                "FLOW_SEMANTIC_MAX_BYTES": str(size),
                "FLOW_SEMANTIC_MAX_TOKENS": str(tokens),
            }
            with patch("os.environ", env):
                self.assertEqual(Limits.from_env(), Limits(calls, size, tokens))

    def test_invalid_setting_reports_only_name_and_range(self):
        invalid = ("0", "-1", "+1", " 1", "1\n", "1.0", "1_0", "５", "secret", "0" * 5000 + "1")
        for field, maximum in BOUNDS:
            name = f"FLOW_SEMANTIC_{field.upper()}"
            for value in (*invalid, str(maximum + 1), f"0{maximum}"):
                with self.subTest(name=name, value=value[:12]), patch("os.environ", {name: value}):
                    with self.assertRaises(LimitsError) as error:
                        Limits.from_env()
                    self.assertEqual(str(error.exception), f"{name} ожидает целое число от 1 до {maximum}.")

    def test_direct_construction_validates_types_and_ranges(self):
        for field, maximum in BOUNDS:
            for value in (True, 1.0, "1", None, 0, maximum + 1):
                with self.subTest(field=field, value=value), self.assertRaises(LimitsError):
                    Limits(**{field: value})
        with self.assertRaises(FrozenInstanceError):
            Limits().max_calls = 5
