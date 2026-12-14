"""Only visible comments can disqualify an otherwise exact source citation."""

import unittest

from proof import comment_only


class ProofTests(unittest.TestCase):
    def test_retry_ui_comment_and_displayed_text_are_different_evidence(self):
        comment = "        // политику при каждом ходе, SlotManager — при каждой аренде слота:"
        status = '$"Политика ретраев хода: {mode} (действует со следующего хода)."'
        self.assertTrue(comment_only(comment, "политику при каждом ходе"))
        self.assertFalse(comment_only(status, "действует со следующего хода"))

    def test_preserve_retry_decisions_and_assignments(self):
        guard = "attempt < _maxAttempts && !yieldedAny && IsRetryable(ex, cancellationToken))"
        self.assertFalse(comment_only(guard, "!yieldedAny"))
        self.assertFalse(comment_only("switch (RetryMode())", "RetryMode()"))
        assignment = "RetryMode = mode; // нормализованное имя в select"
        self.assertFalse(comment_only(assignment, "RetryMode = mode;"))
        self.assertTrue(comment_only(assignment, "// нормализованное имя в select"))

    def test_explicit_comment_openers(self):
        for line in (
            "  /// note",
            "/* note",
            "@* note *@",
            "<!-- note -->",
            "log(); // note",
        ):
            with self.subTest(line=line):
                self.assertTrue(comment_only(line, "note"))

    def test_markers_in_strings_do_not_hide_code_or_real_comments(self):
        for literal in (
            '"https://server/path"',
            "'/* note */'",
            '"@* note *@"',
            "`<!-- note -->`",
            r'"a \" // note"',
        ):
            line = f"send({literal}, data); // tail"
            with self.subTest(line=line):
                self.assertFalse(comment_only(line, literal[1:-1]))
                self.assertFalse(comment_only(line, "data"))
                self.assertTrue(comment_only(line, "tail"))

    def test_slashes_in_urls_and_escaped_slashes_are_ambiguous(self):
        self.assertFalse(comment_only("<a href=https://server/path>link</a>", "server"))
        for pattern in (r"/https?:\/\//", r"/\/*/"):
            line = f"const pattern = {pattern}; next(); // note"
            with self.subTest(pattern=pattern):
                self.assertFalse(comment_only(line, "next()"))
                self.assertTrue(comment_only(line, "note"))

    def test_blocks_end_before_subsequent_code(self):
        for block in ("/* note */", "@* note *@", "<!-- note -->"):
            line = f"run(); {block} next(); // note"
            with self.subTest(block=block):
                self.assertTrue(comment_only(line, "note"))
                self.assertTrue(comment_only(line, block))
                self.assertFalse(comment_only(line, "next()"))
                self.assertFalse(comment_only(line, block + " next"))

    def test_ambiguous_or_repeated_quotes_remain_eligible(self):
        for line in (
            "note(); // note",
            "/* note */ note();",
            'send("note"); // note',
            "* note",
            '"// note',
        ):
            with self.subTest(line=line):
                self.assertFalse(comment_only(line, "note"))
