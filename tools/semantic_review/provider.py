"""One bounded OpenRouter request. The caller validates the model's actual review."""

import json
from contextlib import closing
from dataclasses import dataclass
from decimal import Decimal, InvalidOperation
from http.client import HTTPException, HTTPSConnection

MODEL = "~deepseek/deepseek-flash-latest"
_MAX_RESPONSE = 128 * 1024


@dataclass(frozen=True)
class Completion:
    content: str
    cost: Decimal | None = None


class ProviderError(Exception):
    """Safe to show in a summary. Never propagate the raw transport or model error."""

    def __init__(self, message: str, *, cost: Decimal | None = None):
        super().__init__(message)
        self.cost = cost


def _post(body: bytes, key: str) -> bytes:
    headers = {"Authorization": f"Bearer {key}", "Content-Type": "application/json"}
    # http.client does not follow redirects. An uncertain outcome must not trigger a retry.
    try:
        with closing(HTTPSConnection("openrouter.ai", timeout=60)) as client:
            client.request("POST", "/api/v1/chat/completions", body=body, headers=headers)
            response = client.getresponse()
            if response.status != 200:
                raise ProviderError(f"OpenRouter HTTP {response.status}")
            data = response.read(_MAX_RESPONSE + 1)
    except (HTTPException, OSError, ValueError):
        raise ProviderError("Не удалось получить ответ OpenRouter") from None
    if len(data) > _MAX_RESPONSE:
        raise ProviderError("Ответ OpenRouter превышает 128 КиБ")
    return data


def _number(token: str) -> Decimal | None:
    # A bad number in optional usage metadata must not invalidate the review.
    if len(token) > 64:
        return None
    try:
        return Decimal(token)
    except InvalidOperation:
        return None


def _usage_cost(envelope: object) -> Decimal | None:
    usage = envelope.get("usage") if isinstance(envelope, dict) else None
    cost = usage.get("cost") if isinstance(usage, dict) else None
    if not isinstance(cost, Decimal) or not cost.is_finite():
        return None
    # Bound fixed-point rendering (including zero) and leave room for exact sums.
    if not -18 <= cost.as_tuple().exponent <= 5 or not 0 <= cost < 1_000_000:
        return None
    return cost or Decimal(0)


def _completion(data: bytes, key: str) -> Completion:
    cost = None
    try:
        envelope = json.loads(
            data.decode("utf-8"), parse_float=_number, parse_int=_number, parse_constant=_number
        )
        cost = _usage_cost(envelope)
        choice = envelope["choices"][0]
        if "error" in envelope or "error" in choice or choice["finish_reason"] != "stop":
            raise ProviderError("Генерация DeepSeek не завершилась штатно", cost=cost)
        content = choice["message"]["content"]
    except (ValueError, KeyError, TypeError, IndexError, RecursionError):
        raise ProviderError("Некорректный формат ответа OpenRouter", cost=cost) from None
    if not isinstance(content, str) or not content.strip():
        raise ProviderError("Нет текста ответа DeepSeek", cost=cost)
    if key in content:
        raise ProviderError("Ответ OpenRouter отклонён", cost=cost)
    return Completion(content, cost)


def complete(messages: list[dict[str, str]], *, key: str, max_tokens: int) -> Completion:
    if not key or not key.isascii() or not key.isprintable() or " " in key:
        raise ProviderError("Проверьте OPENROUTER_API_KEY")
    body = json.dumps(
        {
            "model": MODEL,
            "messages": messages,
            "max_tokens": max_tokens,
            "temperature": 0,
            "response_format": {"type": "json_object"},
            "reasoning": {"enabled": False},
            "provider": {"allow_fallbacks": False},
        }
    ).encode("utf-8")
    return _completion(_post(body, key), key)
