"""Check both local mode and the privileged runner without credentials or network."""

import json
import os
import subprocess
import sys
from decimal import Decimal
from pathlib import Path
from unittest.mock import Mock, patch

import check
from bot import BotError, Target
from provider import Completion
from test_evidence import Repo

CLI = Path(__file__).with_name("check.py").resolve()


class CommandTests(Repo):
    def test_local_cli_no_network_without_explicit_send(self):
        self.doc["edges"][0]["description"] = "После выдачи первых данных клиент повторит запрос."
        rev = self.commit()
        env = {**os.environ, "OPENROUTER_API_KEY": "dont-send"}
        cmd = [sys.executable, "-B", str(CLI), "--base", self.base, "--head", rev, "--json"]
        result = subprocess.run(cmd, check=True, cwd=self.root, env=env, capture_output=True, timeout=30)
        body = json.loads(result.stdout)
        self.assertEqual(body["calls"], 0)
        self.assertEqual(body["results"][0]["id"], "retry/01")
        self.assertNotIn("dont-send", str(body))
        env.pop("OPENROUTER_API_KEY")
        result = subprocess.run(cmd + ["--send"], check=False, cwd=self.root, env=env, capture_output=True)
        self.assertEqual(result.returncode, 2)
        self.assertIn(b"OPENROUTER_API_KEY", result.stderr)

    def test_runner_verifies_merge_and_skips_superseded_work(self):
        self.doc["edges"][0]["description"] = "Вызов при ошибке повторяется."
        head = self.commit()
        merge = self.git("commit-tree", "HEAD^{tree}", "-p", self.base, "-p", head, "-m", "ok")
        bot = Mock(repo="owner/repo")
        bot.target.return_value = Target(7, self.base, head, 12, "branch")
        client = Mock(return_value=Completion('{"status":"ok"}', Decimal("0.0000101")))
        with patch.object(check, "fetch_merge", return_value=head):
            with self.assertRaises(ValueError):
                check.run_bot(self.root, bot, {}, "token", send=client)
            client.assert_not_called()
        with patch.object(check, "fetch_merge", return_value=merge):
            text = check.run_bot(self.root, bot, {}, "token", send=client)
            self.assertIn("1/1", text)
            self.assertIn("0.0000101 USD", text)
            self.assertIn("0.0000101 USD", bot.publish.call_args.args[1])
            self.assertIn(head[:8], text)
            self.assertIn(merge, text)
            self.assertNotIn("token", text)
            bot.publish.assert_called_once()
            bot.target.return_value = None
            check.run_bot(self.root, bot, {}, "token", send=client)
            client.assert_called_once()

    def test_reverted_change_replaces_stale_findings_without_spamming_unrelated_pr(self):
        self.write("README.md", "after revert")
        head = self.commit()
        merge = self.git("commit-tree", "HEAD^{tree}", "-p", self.base, "-p", head, "-m", "ok")
        bot = Mock(repo="owner/repo")
        client = Mock()
        with patch.object(check, "fetch_merge", return_value=merge):
            for existing in (False, True):
                bot.target.return_value = Target(7, self.base, head, 12, "branch", has_comment=existing)
                text = check.run_bot(self.root, bot, {}, "token", send=client)
                self.assertIn("Модель не вызывалась", text)
                self.assertEqual(bot.publish.called, existing)
        client.assert_not_called()

    def test_paid_review_survives_failed_publication_in_actions_summary(self):
        from test_review import plan

        event = self.root / "event.json"
        event.write_text("{}", encoding="utf8")
        summary = self.root / "summary.md"
        env = {
            "GITHUB_EVENT_NAME": "workflow_run",
            "GITHUB_EVENT_PATH": str(event),
            "GITHUB_STEP_SUMMARY": str(summary),
            "GITHUB_TOKEN": "fixture",
            "GITHUB_REPOSITORY": "owner/repo",
            "OPENROUTER_API_KEY": "fixture",
            "FLOW_SEMANTIC_MAX_CALLS": "1",
            "FLOW_SEMANTIC_MAX_TOKENS": "321",
        }
        bot = Mock(repo="owner/repo")
        bot.target.return_value = Target(7, "b" * 40, "a" * 40, 12, "branch")
        bot.publish.side_effect = BotError("GitHub API HTTP 403")
        response = (
            b'{"usage":{"cost":0.0000222},"choices":[{"finish_reason":"stop","message":{"content":"{}"}}]}'
        )
        with (
            patch("os.environ", env),
            patch("sys.stderr"),
            patch.object(check, "Bot", return_value=bot),
            patch.object(check, "fetch_merge"),
            patch.object(check, "merge_revision"),
            patch.object(check, "collect", return_value=plan(2)),
            patch("provider._post", return_value=response) as post,
        ):
            self.assertEqual(check.main(["--github"]), 2)
        post.assert_called_once()
        self.assertEqual(json.loads(post.call_args.args[0])["max_tokens"], 321)
        text = summary.read_text(encoding="utf8")
        self.assertIn("0.0000222 USD", text)
        self.assertIn("403", text)
        self.assertNotIn("fixture", text)

    def test_invalid_budget_prevents_requests_and_hides_supplied_value(self):
        with (
            patch("os.environ", {"FLOW_SEMANTIC_MAX_CALLS": "private-value"}),
            patch("sys.stderr") as err,
            patch.object(check, "collect") as collect,
        ):
            self.assertEqual(check.main(["--base", self.base]), 2)
            collect.assert_not_called()
            self.assertIn("FLOW_SEMANTIC_MAX_CALLS", str(err.write.call_args_list))
            self.assertNotIn("private-value", str(err.write.call_args_list))

    def test_disabled_without_key(self):
        bot = Mock(repo="owner/repo")
        bot.target.return_value = None
        check.run_bot(self.root, bot, {}, "")
        bot.target.assert_not_called()
        bot.publish.assert_not_called()

    def test_ci_mode_exclusive(self):
        with self.assertRaises(SystemExit), patch("sys.stderr"):
            check.options(["--github", "--send", "--base", "HEAD"])
