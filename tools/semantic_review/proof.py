"""Check whether a literal quotation is supported only by a comment."""

import re

# Avoid treating URL schemes and escaped slashes as the start of a comment.
_OPEN = re.compile(r"""['"`]|(?<![:\\])//|(?<!\\)/\*|@\*|<!--""")
_CLOSE = {"/*": "*/", "@*": "*@", "<!--": "-->"}


def _after_string(line: str, start: int) -> int:
    pos = start + 1
    while pos < len(line):
        if line[pos] == line[start]:
            return pos + 1
        pos += 2 if line[pos] == "\\" else 1
    return len(line)


def _comments(line: str):
    pos = 0
    while token := _OPEN.search(line, pos):
        marker = token.group()
        if len(marker) == 1:
            pos = _after_string(line, token.start())
            continue
        if marker == "//":
            yield token.start(), len(line)
            return
        close = _CLOSE[marker]
        end = line.find(close, token.end())
        pos = len(line) if end < 0 else end + len(close)
        yield token.start(), pos


def comment_only(line: str, quote: str) -> bool:
    """The caller has already checked that quote is a nonempty substring of this line."""
    hit = line.find(quote)
    for start, end in _comments(line):
        if hit < start:
            return False
        if hit + len(quote) <= end:
            # Keep overlapping matches that extend back into code.
            hit = line.find(quote, end - len(quote) + 1)
            if hit < 0:
                return True
    return False
