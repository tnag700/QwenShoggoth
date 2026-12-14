"""Validated budget for one semantic review run."""

import os
from dataclasses import dataclass

_MAXIMUM = {"max_calls": 64, "max_bytes": 131072, "max_tokens": 8192}


class LimitsError(ValueError):
    def __init__(self, field: str):
        super().__init__(f"FLOW_SEMANTIC_{field.upper()} ожидает целое число от 1 до {_MAXIMUM[field]}.")


@dataclass(frozen=True)
class Limits:
    max_calls: int = 32
    max_bytes: int = 65536
    max_tokens: int = 2200

    def __post_init__(self):
        for field, maximum in _MAXIMUM.items():
            value = getattr(self, field)
            if type(value) is not int or not 1 <= value <= maximum:
                raise LimitsError(field)

    @classmethod
    def from_env(cls) -> "Limits":
        values = {}
        for field, maximum in _MAXIMUM.items():
            raw = os.environ.get(f"FLOW_SEMANTIC_{field.upper()}")
            if not raw:
                continue
            if len(raw) > len(str(maximum)) or not raw.isascii() or not raw.isdecimal():
                raise LimitsError(field)
            values[field] = int(raw)
        return cls(**values)


DEFAULT_LIMITS = Limits()
