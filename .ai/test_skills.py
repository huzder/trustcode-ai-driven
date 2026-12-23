import io
import json
import os
import subprocess
import tempfile
import unittest
from concurrent.futures import CancelledError
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from threading import Barrier, Event
from types import SimpleNamespace
from unittest.mock import call, patch
from urllib.error import HTTPError

import code_generation
import skill_runtime
from code_generation import Repository, VerificationError, run_code, verify
from knowledge import (INITIAL_INGEST, apply_ingest, ingest_schema, read_knowledge, run_ask, run_process, run_reveal,
                       source_kind, static_outline, write_knowledge)
from skill_runtime import (Codex, CodexUsageLimit, Documents, OpenAIHTTPError, Responses, SkillError, atomic_write,
                           fingerprint, json_bytes, validate)
from specifications import SELECTION, SPEC, knowledge_hash, run_specifications, spec_context, spec_schema


PROMPTS = Path(__file__).resolve().parent / "prompts"


def addition(text, *, feature="booking", category="requirements", line=1, **fields):
    return {"feature": feature, "category": category, "text": text,
            "evidence": [{"first": line, "last": line}], "delegated": False, **fields}


class SkillsTest(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name).resolve()
        self.cache = self.root / "cache"
        self.client = Responses(PROMPTS, self.cache, backend="api")
        self.args = SimpleNamespace(kind="auto")

    def docs(self):
        return Documents(self.root, self.cache)

    def test_partial_resolution_and_conflict_preserve_sources(self):
        draft = {"additions": [addition("Limit is 4"), addition("Timezone and ordering?", category="open")]}
        validate(draft, INITIAL_INGEST)
        original = apply_ingest(draft, {}, "contract.md", "original", 1, 1, "text")
        limit = next(key for key, item in original.items() if item["category"] == "requirements")
        open_id = next(key for key, item in original.items() if item["category"] == "open")
        draft = {"additions": [addition("Timezone UTC", links=[])],
                 "merges": [{"target": limit, "evidence": [{"first": 1, "last": 1}], "links": []}],
                 "conflicts": [{"feature": "booking", "text": "Limit is 5", "category": "requirements", "links": [],
                                "question": "Limit 4 or 5?", "target": limit, "evidence": [{"first": 1, "last": 1}]}],
                 "resolutions": [{"target": open_id, "via": [{"group": "additions", "index": 0}], "remaining": "Ordering?"}]}
        schema = ingest_schema(original)
        validate(draft, schema)
        invalid = {**draft, "conflicts": [{**draft["conflicts"][0], "target": open_id}]}
        with self.assertRaisesRegex(SkillError, r"conflicts\[0\]\.target"):
            validate(invalid, schema)
        result = apply_ingest(draft, original, "notice.md", "delta", 1, 1, "text")
        self.assertEqual(result[limit]["text"], "Limit is 4")
        self.assertEqual(len(result[limit]["sources"]), 2)
        self.assertEqual(result[open_id]["remaining"], "Ordering?")
        self.assertEqual(result[result[open_id]["resolved_by"][0]]["text"], "Timezone UTC")
        conflicts = [item for item in result.values() if item["remaining"] == "Limit 4 or 5?"]
        self.assertEqual(conflicts[0]["links"], [limit])
        self.assertIn("Limit is 5", conflicts[0]["text"])

    def test_incremental_requirements_can_narrow_a_delegated_schema_decision(self):
        previous = apply_ingest({"additions": [
            addition("При изменении схемы добавь миграцию.", feature="database-initialization"),
            addition("Менять ли схему базы данных?", feature="database-initialization", category="open", delegated=True),
        ]}, {}, "assignment.md", "baseline", 1, 1, "text")
        confirmed = next(item["id"] for item in previous.values() if item["category"] == "requirements")
        question = next(item["id"] for item in previous.values() if item["category"] == "open")
        only_question = {question: previous[question]}
        self.assertNotIn("conflicts", ingest_schema(only_question)["properties"])
        write_knowledge(self.docs(), {}, previous)
        norms = ("Для реализации функционала применять подход MediatR.",
                 "Для инфраструктурного и общего функционала использовать filters и middlewares ASP.NET Core, когда уместно.",
                 "Самостоятельно не изменять схему базы данных.")
        response = {"additions": [addition(text, feature="global", category="global", links=links) for text, links in
                                  zip(norms, ([], [], [question, confirmed]))],
                    "merges": [], "conflicts": [], "resolutions": [
                        {"target": question, "via": [{"group": "additions", "index": 2}], "remaining": ""}]}

        def model(body, *, report_usage=None):
            schema = json.loads(body)["text"]["format"]["schema"]
            self.assertEqual(schema["properties"]["conflicts"]["items"]["properties"]["target"]["enum"], [confirmed])
            return response

        source = ("inline", "при реализации функционала следует применять Mediatr подход, для инфраструктурного и общего "
                            "функционала используй подходы aspnetcore - filters/middlewares и тд когда уместно, "
                            "самостоятельно не изменяй схему базы данных")
        with patch.object(Responses, "request", side_effect=model) as api, redirect_stdout(io.StringIO()):
            run_process(self.client, self.docs(), source, self.args)
            api.assert_called_once()
        updated = read_knowledge(self.docs())
        self.assertEqual(updated[confirmed], previous[confirmed])
        self.assertEqual(updated[question]["remaining"], "")
        self.assertEqual({item["text"] for item in updated.values() if item["category"] == "global"}, set(norms))
        self.assertEqual({item["id"] for item in updated.values() if item["category"] == "open"}, {question})
        _, schedule = spec_context(updated, "schedule", ("schedule",))
        self.assertTrue(all(text in {item["text"] for item in schedule.values()} for text in norms))

    def test_rejects_claim_without_line_and_question_as_fact(self):
        draft = {"additions": [addition("A", line=7)]}
        with self.assertRaisesRegex(SkillError, "диапазон"):
            apply_ingest(draft, {}, "source", "digest", 1, 6, "text")
        with self.assertRaisesRegex(SkillError, "Открытый вопрос"):
            apply_ingest({"additions": [addition("A")]}, {}, "source", "digest", 1, 1, "composite",
                         [{"kind": "question", "premises": []}])

    def test_first_document_can_add_open_questions_and_merge_its_later_blocks(self):
        first = {"additions": [addition("Limit is 4"), addition("How are ties sorted?", category="open")]}

        def model(body, *, report_usage=None):
            request = json.loads(body)
            knowledge = json.loads(request["input"][1]["content"])["knowledge"]
            schema = request["text"]["format"]["schema"]
            self.assertFalse((self.root / "docs").exists())
            if not knowledge:
                self.assertEqual(schema, INITIAL_INGEST)
                invalid = {"additions": [addition("Tie order?", category="open", question="Tie order?")]}
                with self.assertRaisesRegex(SkillError, r"additions\[0\].*поля"):
                    validate(invalid, schema)
                return first
            target = next(item["id"] for item in knowledge if item["category"] == "requirements")
            self.assertEqual(schema["properties"]["conflicts"]["items"]["properties"]["target"]["enum"], [target])
            return {"additions": [], "conflicts": [], "resolutions": [],
                    "merges": [{"target": target, "links": [], "evidence": [{"first": 2, "last": 2}]}]}

        client = Responses(PROMPTS, self.cache, backend="api", max_output=700)
        source = ("contract.md", "Limit is four. " + "A" * 710 + "\nMax four. " + "B" * 710)
        with patch.object(Responses, "request", side_effect=model) as api, redirect_stdout(io.StringIO()):
            run_process(client, self.docs(), source, self.args)
            self.assertEqual(api.call_count, 2)
        items = read_knowledge(self.docs()).values()
        limit = next(item for item in items if item["category"] == "requirements")
        question = next(item for item in items if item["category"] == "open")
        self.assertEqual([source["first"] for source in limit["sources"]], [1, 2])
        self.assertEqual(question["remaining"], "How are ties sorted?")

    def test_openai_response_format_and_cache(self):
        result = {"features": ["booking"], "reason": "selected"}
        reply = {"status": "completed", "output": [{"type": "reasoning"}, {"type": "message", "content": [
            {"type": "output_text", "text": json.dumps(result)}]}],
            "usage": {"input_tokens": 211, "input_tokens_details": {"cached_tokens": 105}, "output_tokens": 43}}
        with patch.dict(os.environ, {"OPENAI_API_KEY": "mock-key"}), patch.object(skill_runtime, "urlopen") as send, \
                redirect_stderr(io.StringIO()) as logs:
            send.return_value = io.BytesIO(json_bytes(reply))
            self.assertEqual(self.client.ask("generate_code", SELECTION, {"phase": "select"}, dict.copy), result)
            recorded, = (self.cache / "request").glob("*.json")
            recorded.unlink()
            self.assertEqual(self.client.ask("generate_code", SELECTION, {"phase": "select"}, dict.copy), result)
            send.assert_called_once()
            request = send.call_args.args[0]
            payload = json.loads(request.data)
            self.assertEqual(request.full_url, "https://api.openai.com/v1/responses")
            self.assertEqual(payload["model"], "gpt-6.2-sol")
            self.assertEqual(payload["reasoning"], {"effort": "low"})
            self.assertIs(payload["store"], False)
            self.assertIs(payload["text"]["format"]["strict"], True)
            self.assertEqual(payload["input"][0]["role"], "developer")
            self.assertNotIn("temperature", payload)
        response_path = self.client.response_path(payload, "api")
        request_path = self.cache / "request" / response_path.name
        self.assertEqual(json.loads(request_path.read_bytes()), payload)
        self.assertEqual(json.loads(response_path.read_bytes()), result)
        self.assertNotIn(b"mock-key", request_path.read_bytes())
        self.assertEqual(logs.getvalue().splitlines(), [
            f"OpenAI: вход 211, кэш 105, выход 43 токенов -> {request_path.resolve()} {response_path.resolve()}",
            f"OpenAI: локальный кэш -> {request_path.resolve()} {response_path.resolve()}",
        ])

    def test_auto_falls_back_to_codex_once_after_credit_exhaustion(self):
        client = Responses(PROMPTS, self.cache, backend="auto")
        answer = {"features": ["booking"], "reason": "selected"}
        error = HTTPError("https://api.openai.com/v1/responses", 429, "Too Many Requests", {},
                          io.BytesIO(json_bytes({"error": {"code": "credit_balance_exhausted"}})))
        with patch.dict(os.environ, {"OPENAI_API_KEY": "mock-key"}), patch.object(skill_runtime, "urlopen", side_effect=error) as api, \
                patch.object(Codex, "request", return_value=answer) as codex, redirect_stderr(io.StringIO()):
            first = {"phase": "select", "request": "A"}
            second = {"phase": "select", "request": "B"}
            self.assertEqual(client.ask("generate_code", SELECTION, first, dict.copy), answer)
            self.assertEqual(client.ask("generate_code", SELECTION, second, dict.copy), answer)
            self.assertEqual(Responses(PROMPTS, self.cache, backend="codex").ask("generate_code", SELECTION, first, dict.copy), answer)
            self.assertEqual(codex.call_count, 2)
            api.assert_called_once()

    def test_api_only_preserves_credit_exhaustion_error(self):
        failure = OpenAIHTTPError(429, "credit_balance_exhausted")
        with patch.object(Responses, "request", side_effect=failure), patch.object(Codex, "request") as codex:
            with self.assertRaisesRegex(SkillError, "credit_balance_exhausted"):
                self.client.ask("generate_code", SELECTION, {"phase": "select"}, dict.copy)
            codex.assert_not_called()

    def test_auto_without_api_key_uses_codex_directly(self):
        answer = {"features": ["booking"], "reason": "selected"}
        client = Responses(PROMPTS, self.cache)
        with patch.dict(os.environ, {"OPENAI_API_KEY": ""}), patch.object(Responses, "request") as api, \
                patch.object(Codex, "request", return_value=answer) as codex:
            self.assertEqual(client.ask("generate_code", SELECTION, {"phase": "select"}, dict.copy), answer)
            codex.assert_called_once()
            api.assert_not_called()

    def test_codex_cooldown_stops_additional_requests_in_same_run(self):
        event = {"type": "error", "message": "You’ve hit your usage limit. Upgrade or try again at 9:14 AM."}
        process = subprocess.CompletedProcess([], 1, (json.dumps(event) + "\n").encode(), b"")
        with self.assertRaisesRegex(CodexUsageLimit, "9:14 AM"):
            Codex.check_run(process)
        client = Responses(PROMPTS, self.cache, backend="codex")
        with patch.object(Codex, "request", side_effect=CodexUsageLimit("Лимит исчерпан.")) as model:
            for input_text in ("first", "second"):
                with self.assertRaises(CodexUsageLimit):
                    client.ask("generate_code", SELECTION, {"input": input_text}, dict.copy)
        model.assert_called_once()

    def test_codex_backend_sends_only_stdin_and_uses_isolated_profile(self):
        answer = {"features": ["booking"], "reason": "selected"}
        context = {"phase": "select", "request": "synthetic question"}
        visited = []

        def run(args, directory, env, *, data=None, timeout=15):
            visited.append(directory)
            self.assertTrue(directory.is_dir())
            self.assertFalse(directory.is_relative_to(self.root))
            self.assertNotIn("OPENAI_API_KEY", env)
            self.assertNotIn("CODEX_THREAD_ID", env)
            if args[-2:] == ["login", "status"]:
                self.assertIsNone(data)
                return subprocess.CompletedProcess(args, 0, b"", b"Logged in using ChatGPT\n")
            self.assertEqual(timeout, 600)
            self.assertEqual(data, json.dumps(context, separators=(",", ":"), sort_keys=True).encode())
            self.assertIn("--ephemeral", args)
            self.assertIn('default_permissions="skill-readonly"', args)
            self.assertIn('permissions.skill-readonly.network.enabled=false', args)
            self.assertIn("shell_tool", args)
            self.assertIn("--ignore-user-config", args)
            self.assertEqual(args[args.index("--cd") + 1], str(directory))
            schema = Path(args[args.index("--output-schema") + 1])
            self.assertEqual(json.loads(schema.read_bytes()), SELECTION)
            Path(args[args.index("--output-last-message") + 1]).write_bytes(json_bytes(answer))
            event = json.dumps({
                "type": "turn.completed", "usage": {"input_tokens": 9719, "cached_input_tokens": 0, "output_tokens": 2511},
            })
            return subprocess.CompletedProcess(args, 0, event.encode() + b"\n", b"")

        client = Responses(PROMPTS, self.cache, backend="codex", codex_timeout=600)
        with patch.dict(os.environ, {"OPENAI_API_KEY": "mock-key", "CODEX_THREAD_ID": "parent"}), \
                patch.object(skill_runtime.shutil, "which", return_value="/fake/codex"), patch.object(Codex, "run", side_effect=run), \
                patch.object(Responses, "request") as api, redirect_stderr(io.StringIO()) as logs:
            self.assertEqual(client.ask("generate_code", SELECTION, context, dict.copy), answer)
            self.assertEqual(client.ask("generate_code", SELECTION, context, dict.copy), answer)
            self.assertEqual(len(visited), 2)
            api.assert_not_called()
        self.assertEqual(visited[0], visited[1])
        self.assertFalse(visited[0].exists())
        response_path, = (self.cache / "responses").glob("codex-*.json")
        request_path = self.cache / "request" / response_path.name
        request = json.loads(request_path.read_bytes())
        self.assertEqual(json.loads(request["input"][1]["content"]), context)
        self.assertEqual(json.loads(response_path.read_bytes()), answer)
        self.assertEqual(logs.getvalue().splitlines(), [
            f"Codex: вход 9719, кэш 0, выход 2511 токенов -> {request_path.resolve()} {response_path.resolve()}",
            f"Codex: локальный кэш -> {request_path.resolve()} {response_path.resolve()}",
        ])

    def test_codex_reports_progress_without_resending_input(self):
        args = ["codex", "exec", "-"]
        with patch.object(subprocess, "Popen") as spawn, \
                patch.object(skill_runtime.time, "monotonic", side_effect=[0, 0, 60, 60]), \
                redirect_stderr(io.StringIO()) as logs:
            process = spawn.return_value.__enter__.return_value
            process.returncode = 0
            process.communicate.side_effect = [subprocess.TimeoutExpired(args, 60), (b"answer", b"")]
            result = Codex.run(args, self.root, {}, data=b"question", timeout=90)
        self.assertEqual(result.stdout, b"answer")
        self.assertEqual(process.communicate.call_args_list, [call(b"question", timeout=60), call(None, timeout=30)])
        self.assertIn("выполняется 60 с.", logs.getvalue())

    @unittest.skipUnless(os.name == "posix", "POSIX process groups")
    def test_cancelled_codex_request_stops_its_subprocess(self):
        cancelled = Event()
        args = ["codex", "exec", "-"]

        def communicate(data=None, timeout=None):
            if timeout is not None:
                cancelled.set()
                raise subprocess.TimeoutExpired(args, timeout)
            return b"", b""

        with patch.object(subprocess, "Popen") as spawn, patch.object(os, "killpg") as kill:
            process = spawn.return_value.__enter__.return_value
            process.pid = 42
            process.communicate.side_effect = communicate
            with self.assertRaises(CancelledError):
                Codex.run(args, self.root, {}, data=b"question", timeout=90, cancelled=cancelled)
        kill.assert_called_once_with(42, skill_runtime.signal.SIGKILL)
        self.assertEqual(process.communicate.call_args_list, [call(b"question", timeout=1), call()])

    def test_rejected_reply_is_traceable_and_not_reused(self):
        client = Responses(PROMPTS, self.cache, backend="codex")
        invalid = {"features": "booking", "reason": "wrong shape"}
        valid = {"features": ["booking"], "reason": "selected"}
        context = {"phase": "select"}

        def model(payload, *, report_usage):
            report_usage(120, 20, 15)
            if (self.cache / "failures").exists():
                return valid
            return invalid

        with patch.object(Codex, "request", side_effect=model) as provider, redirect_stderr(io.StringIO()) as logs:
            with self.assertRaisesRegex(SkillError, "features"):
                client.ask("generate_code", SELECTION, context, dict.copy)
            self.assertEqual(list((self.cache / "responses").glob("*.json")), [])
            rejected, = (self.cache / "failures").glob("codex-*.json")
            self.assertEqual(json.loads(rejected.read_bytes()), invalid)
            self.assertEqual(client.ask("generate_code", SELECTION, context, dict.copy), valid)
            self.assertEqual(provider.call_count, 2)
        response_path = self.cache / "responses" / rejected.name
        request_path = self.cache / "request" / rejected.name
        self.assertEqual(json.loads(response_path.read_bytes()), valid)
        self.assertIn(f"ответ отклонён -> {request_path.resolve()} {rejected.resolve()}", logs.getvalue())

    def test_static_code_evidence_cannot_change_a_business_contract(self):
        source = "def reserve(limit):\n    return limit - 1\n"
        self.assertEqual(source_kind("inline", source, "auto"), "code")
        self.assertEqual(static_outline("inline", source, source.splitlines()), {1: "reserve"})
        with self.assertRaisesRegex(SkillError, "Статический анализ"):
            apply_ingest({"additions": [addition("New contract")]}, {}, "source.py", "digest", 1, 2, "code")

    def test_publication_resumes_after_partial_write(self):
        docs = self.docs()
        first = "docs/business/index.json"
        second = "docs/open/index.json"
        old = [{"old": True}]
        new = [{"new": True}]
        atomic_write(self.root / first, json_bytes(new))
        atomic_write(self.root / second, json_bytes(old))
        atomic_write(docs.journal, json_bytes({first: {"before": None, "value": new},
                                             second: {"before": fingerprint(json_bytes(old)), "value": new}}))
        reader = Documents(self.root, self.cache, read_only=True)
        reader.recover()
        self.assertEqual(reader.load(second), new)
        self.assertEqual((self.root / second).read_bytes(), json_bytes(old))
        self.assertTrue(docs.journal.exists())
        docs.recover()
        self.assertEqual(docs.load(second), new)
        self.assertFalse(docs.journal.exists())

    def test_ask_outputs_a_grounded_read_only_answer_and_caches_it(self):
        records = apply_ingest({"additions": [addition("GET /schedule не требует Idempotency-Key.", feature="schedule")]},
                               {}, "contract.md", "original", 1, 1, "text")
        write_knowledge(self.docs(), {}, records)
        index = self.root / "docs/requirements/index.json"
        original = index.read_bytes()
        question = "У каких эндпоинтов нет обязательного ключа идемпотентности?"
        answer = "- `GET /schedule` — посмотреть расписание."

        def model(body, *, report_usage=None):
            request = json.loads(body)
            context = json.loads(request["input"][1]["content"])
            self.assertEqual(request["text"]["format"]["name"], "ask_knowledgebase")
            self.assertEqual(context["question"], question)
            self.assertEqual(context["knowledge"][0]["text"], "GET /schedule не требует Idempotency-Key.")
            self.assertNotIn("sources", context["knowledge"][0])
            return {"answer": answer, "status": "answered", "knowledge": [next(iter(records))]}

        output = io.StringIO()
        with patch.object(Responses, "request", side_effect=model) as api, redirect_stdout(output):
            for _ in range(2):
                run_ask(self.client, Documents(self.root, self.cache, read_only=True), ("inline", question), self.args)
            api.assert_called_once()
        self.assertEqual(output.getvalue(), f"{answer}\n\nИсточники в базе\n- docs/requirements/index.json\n" * 2)
        self.assertEqual(index.read_bytes(), original)

    def test_ask_avoids_a_request_for_an_empty_base_and_rejects_unknown_references(self):
        question = ("inline", "Как устроено расписание?")
        with patch.object(Responses, "request") as api, redirect_stdout(io.StringIO()) as output:
            run_ask(self.client, self.docs(), question, self.args)
            api.assert_not_called()
            self.assertIn("База знаний пуста", output.getvalue())

        records = apply_ingest({"additions": [addition("Расписание возвращается по страницам.")]}, {},
                               "contract.md", "original", 1, 1, "text")
        write_knowledge(self.docs(), {}, records)
        invented = {"answer": "Полностью готово.", "status": "answered", "knowledge": ["k-unknown"]}
        with patch.object(Responses, "request", return_value=invented), self.assertRaisesRegex(SkillError, "k-unknown"):
            run_ask(self.client, self.docs(), question, self.args)

    def test_spec_schema_only_allows_knowledge_and_questions_in_scope(self):
        known = {
            "k-schedule": {"category": "requirements"},
            "k-choice": {"category": "open", "delegated": True, "remaining": "Choose the order."},
            "k-question": {"category": "open", "delegated": False, "remaining": "Who has access?"},
            "k-closed": {"category": "open", "delegated": True, "remaining": ""},
        }
        schema = spec_schema(known, "schedule", ("booking", "schedule"))
        result = {"title": "Schedule", "summary": "Read the schedule", "dependencies": ["booking"], "gaps": [],
                  "contracts": [{"name": "GET /schedule", "inputs": [], "outcomes": ["200"], "knowledge": ["k-schedule"]}],
                  "rules": [{"behavior": "Sort the list", "knowledge": ["k-schedule"]}],
                  "scenarios": [{"id": "list", "given": [], "when": "Request the schedule", "then": ["200"],
                                 "knowledge": ["k-schedule"]}],
                  "decisions": [{"open_id": "k-choice", "choice": "By date", "rationale": "Stable order"}]}
        validate(result, schema)
        for section in ("contracts", "rules", "scenarios"):
            for identifier in ("k-e6ad-placeholder", "k-question"):
                invalid = {**result, section: [{**result[section][0], "knowledge": [identifier]}]}
                with self.subTest(section=section, identifier=identifier), self.assertRaisesRegex(SkillError, "knowledge"):
                    validate(invalid, schema)
        with self.assertRaisesRegex(SkillError, "open_id"):
            validate({**result, "decisions": [{**result["decisions"][0], "open_id": "k-closed"}]}, schema)
        with self.assertRaisesRegex(SkillError, "dependencies"):
            validate({**result, "dependencies": ["schedule"]}, schema)

    def test_spec_reuses_valid_legacy_cache_and_regenerates_invalid_references(self):
        scopes = ("booking", "schedule")
        records = apply_ingest({"additions": [addition(f"{feature} returns 200", feature=feature) for feature in scopes]},
                               {}, "requirements.md", "origin", 1, 1, "text")
        write_knowledge(self.docs(), {}, records)
        ids = {item["feature"]: key for key, item in records.items()}

        def spec(feature, key):
            return {"title": feature, "summary": feature, "dependencies": [], "decisions": [], "gaps": [], "rules": [],
                    "contracts": [{"name": feature, "inputs": [], "outcomes": ["200"], "knowledge": [key]}],
                    "scenarios": [{"id": "works", "given": [], "when": "Make a request", "then": ["200"], "knowledge": [key]}]}

        legacy = [spec("booking", ids["booking"]), spec("schedule", "k-e6ad-placeholder")]
        with patch.object(Responses, "request", side_effect=legacy):
            for feature in scopes:
                context, _ = spec_context(records, feature, scopes)
                self.client.ask("generate_specifications", SPEC, {"phase": "specify", **context}, dict.copy)

        def regenerate(body, *, report_usage=None):
            payload = json.loads(body)
            self.assertEqual(json.loads(payload["input"][1]["content"])["feature"], "schedule")
            self.assertEqual(payload["text"]["format"]["schema"]["$defs"]["knowledge_id"]["enum"], [ids["schedule"]])
            return spec("schedule", ids["schedule"])

        with patch.object(Responses, "request", side_effect=regenerate) as api, redirect_stdout(io.StringIO()):
            run_specifications(self.client, self.docs(), ("inline", ""), self.args)
            api.assert_called_once()
        for feature in scopes:
            stored = self.docs().load(f"docs/specifications/{feature}.json")
            self.assertEqual(stored["spec"], spec(feature, ids[feature]))

    def test_bulk_specifications_resume_after_a_later_feature_fails(self):
        records = apply_ingest({"additions": [
            addition("Create a booking", feature="booking"),
            addition("Show a new booking in the schedule", feature="schedule"),
        ]}, {}, "requirements.md", "origin", 1, 1, "text")
        write_knowledge(self.docs(), {}, records)
        ids = {item["feature"]: key for key, item in records.items()}

        def reply(body, *, report_usage=None):
            feature = json.loads(json.loads(body)["input"][1]["content"])["feature"]
            key = ids[feature]
            return {"title": feature, "summary": f"Implement {feature}", "rules": [], "gaps": [], "decisions": [],
                    "dependencies": ["booking"] if feature == "schedule" else [],
                    "contracts": [{"name": feature, "inputs": [], "outcomes": ["200"], "knowledge": [key]}],
                    "scenarios": [{"id": "works", "given": [], "when": "Make a request", "then": ["200"], "knowledge": [key]}]}

        def interrupt_schedule(body, *, report_usage=None):
            result = reply(body)
            if result["title"] == "schedule":
                raise SkillError("Codex CLI не завершился за 600 с.")
            return result

        with patch.object(Responses, "request", side_effect=interrupt_schedule), redirect_stdout(io.StringIO()) as output:
            with self.assertRaisesRegex(SkillError, "Спецификация schedule"):
                run_specifications(self.client, self.docs(), ("inline", ""), self.args)
            self.assertIn("Спецификация booking записана", output.getvalue())
        self.assertIsNotNone(self.docs().load("docs/specifications/booking.json"))
        self.assertIsNone(self.docs().load("docs/specifications/schedule.json"))
        for path in (self.cache / "responses").glob("*.json"):
            path.unlink()

        with patch.object(Responses, "request", side_effect=reply) as api, redirect_stdout(io.StringIO()):
            run_specifications(self.client, self.docs(), ("inline", ""), self.args)
            api.assert_called_once()
        saved = self.docs().load("docs/specifications/schedule.json")
        self.assertEqual(saved["spec"]["dependencies"], ["booking"])

    def test_bulk_specifications_run_independent_requests_in_parallel(self):
        records = apply_ingest({"additions": [addition(f"Read {name}", feature=name) for name in ("booking", "schedule")]},
                               {}, "requirements.md", "origin", 1, 1, "text")
        write_knowledge(self.docs(), {}, records)
        barrier = Barrier(2, timeout=5)

        def reply(body, *, report_usage=None):
            context = json.loads(json.loads(body)["input"][1]["content"])
            feature = context["feature"]
            key, = [item["id"] for item in context["knowledge"] if item["feature"] == feature]
            barrier.wait()
            return {"title": feature, "summary": f"Read {feature}", "rules": [], "gaps": [], "decisions": [], "dependencies": [],
                    "contracts": [{"name": f"GET /{feature}", "inputs": [], "outcomes": ["200"], "knowledge": [key]}],
                    "scenarios": [{"id": "works", "given": [], "when": "Read", "then": ["200"], "knowledge": [key]}]}

        args = SimpleNamespace(jobs=2)
        with patch.object(Responses, "request", side_effect=reply) as api, redirect_stdout(io.StringIO()):
            run_specifications(self.client, self.docs(), ("inline", ""), args)
            run_specifications(self.client, self.docs(), ("inline", ""), args)
            self.assertEqual(api.call_count, 2)
        self.assertEqual(sorted(path.stem for path in (self.root / "docs/specifications").glob("*.json")),
                         ["booking", "schedule"])

    def test_specification_request_in_natural_language_selects_one_matching_function(self):
        requested = "создай спецификацию на расчет загруженности залов"
        knowledge = apply_ingest({"additions": [
            addition("`GET /analytics/load` возвращает загруженность залов по дням.", feature="analytics-load"),
            addition("В API есть расписание занятий и расчёт загруженности залов.", feature="enrollment-api", category="planned"),
            addition("`GET /schedule` возвращает расписание для выбранного зала.", feature="schedule"),
        ]}, {}, "requirements.md", "origin", 1, 1, "text")
        write_knowledge(self.docs(), {}, knowledge)
        analytics_id = next(key for key, item in knowledge.items() if item["feature"] == "analytics-load")

        def model(body, *, report_usage=None):
            payload = json.loads(body)
            result_format = payload["text"]["format"]
            context = json.loads(payload["input"][1]["content"])
            if result_format["name"] == "select_specifications":
                self.assertEqual(context["request"], requested)
                self.assertEqual(result_format["schema"]["properties"]["features"]["items"]["enum"],
                                 ["analytics-load", "enrollment-api", "schedule"])
                catalog = {entry["feature"]: entry for entry in context["catalog"]}
                self.assertEqual(catalog["analytics-load"]["entrypoints"], ["GET /analytics/load"])
                return {"features": ["analytics-load"], "reason": "Запрошена загруженность залов."}
            self.assertEqual(result_format["name"], "generate_specifications")
            self.assertEqual(context["feature"], "analytics-load")
            return {"title": "Загруженность залов", "summary": "Подсчёт загруженности", "dependencies": [], "rules": [],
                    "decisions": [], "gaps": [], "contracts": [{"name": "GET /analytics/load", "inputs": [],
                                                                "outcomes": ["200"], "knowledge": [analytics_id]}],
                    "scenarios": [{"id": "load-by-day", "given": [], "when": "Запросить загруженность",
                                   "then": ["Получена сводка по дням"], "knowledge": [analytics_id]}]}

        with patch.object(Responses, "request", side_effect=model) as api, redirect_stdout(io.StringIO()):
            run_specifications(self.client, self.docs(), ("inline", requested), self.args)
            self.assertEqual(api.call_count, 2)
            run_specifications(self.client, self.docs(), ("inline", requested), self.args)
            run_specifications(self.client, self.docs(), ("inline", "analytics-load"), self.args)
            self.assertEqual(api.call_count, 2)
        specs = self.root / "docs/specifications"
        self.assertEqual([path.name for path in specs.iterdir()], ["analytics-load.json"])
        stored = self.docs().load("docs/specifications/analytics-load.json")
        self.assertEqual(stored["spec"]["contracts"][0]["name"], "GET /analytics/load")

    def init_repo(self):
        repo = Repository(self.root)
        repo.git("init", "-q")
        repo.git("config", "user.email", "test@example.com")
        repo.git("config", "user.name", "Skill Test")
        (self.root / "WebApi").mkdir()
        (self.root / "WebApi/Program.cs").write_bytes(b"// base\n")
        (self.root / "README.md").write_bytes(b"# Before\n")
        repo.git("add", ".")
        repo.git("commit", "-qm", "base")
        (self.root / "README.md").write_bytes(b"# Staged\n")
        repo.git("add", "README.md")
        return repo

    def write_graph_specs(self, dependencies, padding=0):
        records = apply_ingest({"additions": [addition(f"Read {name}", feature=name) for name in dependencies]},
                               {}, "requirements.md", "origin", 1, 1, "text")
        write_knowledge(self.docs(), {}, records)
        paths = {}
        for feature, edges in dependencies.items():
            key = next(key for key, item in records.items() if item["feature"] == feature)
            context, _ = spec_context(records, feature, sorted(dependencies))
            paths[feature] = self.root / f"docs/specifications/{feature}.json"
            atomic_write(paths[feature], json_bytes({
                "version": 1, "feature": feature, "generator": "test", "knowledge_hash": knowledge_hash(context), "blockers": [],
                "spec": {"title": feature, "summary": feature + " " + "x" * padding, "dependencies": edges,
                         "rules": [], "gaps": [], "decisions": [],
                         "contracts": [{"name": f"GET /{feature}", "inputs": [], "outcomes": ["200"], "knowledge": [key]}],
                         "scenarios": [{"id": "works", "given": [], "when": "Read", "then": ["200"], "knowledge": [key]}]}}))
        return paths

    def graph_proposal(self, feature, data):
        test = f"WebApi.Tests/{feature}.cs"
        edits = []
        if test not in data["available_paths"]:
            edits = [{"op": "create", "path": f"WebApi/{feature}.cs", "before": "", "after": f"class {feature} {{}}"},
                     {"op": "create", "path": test, "before": "", "after": "void Works() {}"}]
        return {"status": "implement" if edits else "already_implemented", "summary": f"Implement {feature}",
                "read": [], "edits": edits, "assumptions": [],
                "coverage": [{"case": f"{feature}/works", "path": test, "method": f"WebApi.Tests.{feature}.Works"}]}

    def test_pipeline_groups_commits_and_skips_repeat_requests(self):
        repo = self.init_repo()
        original_head = repo.head()

        def model(body, *, report_usage=None):
            request = json.loads(body)
            role = request["text"]["format"]["name"]
            data = json.loads(request["input"][1]["content"])
            if role == "process_requirements":
                if data["kind"] == "composite":
                    return {"additions": [addition("Booking changes the free-seat count", links=[])],
                            "merges": [], "conflicts": [], "resolutions": []}
                return {"additions": [addition("Booking uses a seat"), addition("Schedule lists free seats", feature="schedule", line=2)]}
            if role == "reveal_composite_knowledges":
                return {"findings": [{"feature": "booking", "kind": "entailed", "text": "Booking changes the free-seat count",
                                      "premises": [item["id"] for item in data["knowledge"]]}]}
            if role == "generate_specifications":
                feature = data["feature"]
                ids = [item["id"] for item in data["knowledge"] if item["feature"] == feature]
                return {"title": feature, "summary": f"Implement {feature}", "dependencies": [],
                        "contracts": [{"name": feature, "inputs": [], "outcomes": ["200"], "knowledge": ids}],
                        "rules": [], "decisions": [], "gaps": [], "scenarios": [
                            {"id": "works", "given": ["An open class"], "when": "Call API", "then": ["200"], "knowledge": ids}]}
            if data["phase"] == "select":
                return {"features": ["schedule", "booking"], "reason": "Both contracts are requested"}
            feature = data["specifications"][0]["feature"]
            return {"status": "implement", "summary": f"Implement {feature}", "read": [], "edits": [
                {"op": "create", "path": f"WebApi/{feature}.cs", "before": "", "after": f"// {feature}\n"},
                {"op": "create", "path": f"WebApi.Tests/{feature}.cs", "before": "", "after": "void Works() {}\n"}],
                    "coverage": [{"case": f"{feature}/works", "path": f"WebApi.Tests/{feature}.cs",
                                  "method": f"WebApi.Tests.{feature}.Works"}], "assumptions": []}

        real_command = code_generation.command

        def command(args, directory, **options):
            if Path(args[0]).name != "dotnet":
                return real_command(args, directory, **options)
            target = Path(args[-1])
            target.mkdir()
            paths = sorted((directory / "WebApi.Tests").glob("*.cs"))
            definitions = "".join(f'<UnitTest id="{file.stem}"><TestMethod className="WebApi.Tests.{file.stem}" '
                                  f'name="Works"/></UnitTest>' for file in paths)
            results = "".join(f'<UnitTestResult testId="{file.stem}" outcome="Passed"/>' for file in paths)
            (target / "results.trx").write_text(f"<TestRun>{definitions}{results}</TestRun>", encoding="utf-8")
            return subprocess.CompletedProcess(args, 0, b"", b"")

        with patch.object(Responses, "request", side_effect=model) as api, patch.object(code_generation, "command", command), \
                patch.object(code_generation.shutil, "which", return_value="/fake/dotnet"), redirect_stdout(io.StringIO()):
            source = ("requirements.md", "Booking uses a seat\nSchedule lists free seats")
            run_process(self.client, self.docs(), source, self.args)
            run_process(self.client, self.docs(), source, self.args)
            self.assertEqual(api.call_count, 1)
            run_reveal(self.client, self.docs(), ("inline", ""), self.args)
            knowledge = read_knowledge(self.docs())
            derived = next(item for item in knowledge.values() if item["text"] == "Booking changes the free-seat count")
            self.assertEqual(len(derived["links"]), 2)
            self.assertTrue(derived["sources"][0]["label"].startswith("composite:"))
            run_reveal(self.client, self.docs(), ("inline", ""), self.args)
            self.assertEqual(api.call_count, 3)
            run_specifications(self.client, self.docs(), ("inline", ""), self.args)
            run_specifications(self.client, self.docs(), ("inline", ""), self.args)
            self.assertEqual(api.call_count, 5)
            run_code(self.client, self.docs(), ("inline", "Implement booking and schedule"), self.args)
            run_code(self.client, self.docs(), ("inline", "booking schedule"), self.args)
            self.assertEqual(api.call_count, 8)

        self.assertEqual(repo.git("rev-list", "--count", f"{original_head}..HEAD").strip(), b"2")
        self.assertEqual(repo.git("diff", "--cached", "--name-only").strip(), b"README.md")
        self.assertEqual(repo.git("show", "HEAD:README.md"), b"# Before\n")
        self.assertIn(b"WebApi.Tests/booking.cs", repo.git("diff", "--name-only", original_head, "HEAD"))

    def test_code_graph_reuses_shared_dependency_and_only_rebuilds_affected_nodes(self):
        repo = self.init_repo()
        start = repo.head()
        paths = self.write_graph_specs({"shared": [], "booking": ["shared"], "schedule": ["shared"],
                                        "integration": ["booking", "schedule"], "unrelated": []})
        barrier = Barrier(2, timeout=5)
        calls = []

        def model(body, *, report_usage=None):
            data = json.loads(json.loads(body)["input"][1]["content"])
            feature = data["specifications"][0]["feature"]
            calls.append(feature)
            answer = self.graph_proposal(feature, data)
            if feature in ("booking", "schedule") and calls.count(feature) == 1:
                self.assertEqual(data["files"]["WebApi/Program.cs"], "// base\n")
                self.assertEqual([entry["feature"] for entry in data["prerequisite_contracts"]], ["shared"])
                self.assertIn("WebApi/shared.cs", data["available_paths"])
                barrier.wait()
                answer["edits"].append({"op": "replace", "path": "WebApi/Program.cs", "before": "// base",
                                        "after": f"// base\n// {feature}"})
            if feature == "integration":
                self.assertTrue({"WebApi/booking.cs", "WebApi/schedule.cs"} <= set(data["available_paths"]))
            return answer

        def verify_snapshot(checkout, results, methods):
            if (checkout / "WebApi/integration.cs").exists():
                self.assertTrue((checkout / "WebApi/booking.cs").is_file())
                self.assertTrue((checkout / "WebApi/schedule.cs").is_file())
                self.assertIn("// booking", (checkout / "WebApi/Program.cs").read_text())
                self.assertIn("// schedule", (checkout / "WebApi/Program.cs").read_text())

        source = ("inline", "integration")
        args = SimpleNamespace(jobs=2)
        with patch.object(Responses, "request", side_effect=model), \
                patch.object(code_generation, "verify", side_effect=verify_snapshot) as tests, \
                patch.object(code_generation.shutil, "which", return_value="/fake/dotnet"), redirect_stdout(io.StringIO()):
            run_code(self.client, self.docs(), source, args)
            self.assertEqual(calls[0], "shared")
            self.assertCountEqual(calls[1:3], ["booking", "schedule"])
            self.assertEqual(calls[3:], ["integration"])
            self.assertEqual(tests.call_count, 4)
            run_code(self.client, self.docs(), source, args)
            self.assertEqual(len(calls), 4)
            self.assertEqual(tests.call_count, 4)

            path = self.root / "WebApi/Unrelated.cs"
            atomic_write(path, b"class Other {}\n")
            repo.git("add", "--", "WebApi/Unrelated.cs")
            repo.git("commit", "--only", "-qm", "Add unrelated source", "--", "WebApi/Unrelated.cs")
            run_code(self.client, self.docs(), source, args)
            self.assertEqual(len(calls), 4)
            self.assertEqual(tests.call_count, 5)
            self.assertEqual(len(tests.call_args.args[2]), 4)

            shared = json.loads(paths["shared"].read_bytes())
            shared["spec"]["contracts"][0]["outcomes"] = ["200 with metadata"]
            atomic_write(paths["shared"], json_bytes(shared))
            run_code(self.client, self.docs(), source, args)
            self.assertEqual(calls[4], "shared")
            self.assertCountEqual(calls[5:], ["booking", "schedule"])

            paths["shared"].unlink()
            with self.assertRaisesRegex(SkillError, "integration: зависимости ещё не готовы"):
                run_code(self.client, self.docs(), source, args)
            self.assertEqual(len(calls), 7)

        self.assertEqual(repo.git("rev-list", "--count", f"{start}..HEAD").strip(), b"5")
        self.assertEqual(repo.git("diff", "--cached", "--name-only").strip(), b"README.md")

    def test_pipeline_preserves_last_runnable_draft_and_continues(self):
        repo = self.init_repo()
        self.write_graph_specs({"booking": [], "schedule": ["booking"], "unrelated": []})
        red_method = "WebApi.Tests.booking.Works"
        real_command = code_generation.command

        def model(body, *, report_usage=None):
            data = json.loads(json.loads(body)["input"][1]["content"])
            feature = data["specifications"][0]["feature"]
            if not data.get("repair_in_place"):
                return self.graph_proposal(feature, data)
            self.assertEqual(feature, "booking")
            if "error CS1002" in data["diagnostic"]:
                return {"status": "blocked", "summary": "The booking contract needs clarification.", "read": [],
                        "edits": [], "coverage": [], "assumptions": []}
            return {"status": "implement", "summary": "Attempt to fix booking", "read": [], "assumptions": [],
                    "coverage": data["coverage"], "edits": [{"op": "replace", "path": "WebApi/booking.cs",
                                                             "before": "class booking {}", "after": "BROKEN"}]}

        def command(args, directory, **options):
            if Path(args[0]).name != "dotnet":
                return real_command(args, directory, **options)
            booking = directory / "WebApi/booking.cs"
            if booking.is_file() and "BROKEN" in booking.read_text():
                return subprocess.CompletedProcess(args, 1, b"WebApi/booking.cs(1,1): error CS1002: ; expected", b"")
            reports = Path(args[-1])
            reports.mkdir()
            entries = []
            tests = sorted((directory / "WebApi.Tests").glob("*.cs"))
            for test in tests:
                name = test.stem
                outcome = "Failed" if name == "booking" else "Passed"
                detail = ("<Output><ErrorInfo><Message>Expected: 2. Actual: 0.</Message></ErrorInfo></Output>"
                          if outcome == "Failed" else "")
                entries.append(f'<UnitTest id="{name}"><TestMethod className="WebApi.Tests.{name}" name="Works"/></UnitTest>'
                               f'<UnitTestResult testId="{name}" outcome="{outcome}">{detail}</UnitTestResult>')
            (reports / "results.trx").write_text("<TestRun>" + "".join(entries) + "</TestRun>", encoding="utf-8")
            return subprocess.CompletedProcess(args, int(any(test.stem == "booking" for test in tests)), b"", b"")

        with patch.object(Responses, "request", side_effect=model) as api, patch.object(code_generation, "command", command), \
                patch.object(code_generation.shutil, "which", return_value="/fake/dotnet"), \
                redirect_stdout(io.StringIO()) as stdout, redirect_stderr(io.StringIO()) as stderr:
            run_code(self.client, self.docs(), ("inline", "schedule"), self.args)
            self.assertEqual(api.call_count, 4)
            run_code(self.client, self.docs(), ("inline", "schedule"), self.args)
            self.assertEqual(api.call_count, 4)
            run_code(self.client, self.docs(), ("inline", "unrelated"), self.args)
            self.assertEqual(api.call_count, 5)

        self.assertIn("Expected: 2. Actual: 0.", stderr.getvalue())
        self.assertIn("черновик из кэша", stdout.getvalue())
        self.assertIn(red_method, stdout.getvalue())
        self.assertEqual(repo.git("show", "HEAD:WebApi/booking.cs"), b"class booking {}\n")
        self.assertIn(b"Works()", repo.git("show", "HEAD:WebApi.Tests/booking.cs"))
        self.assertIn(b"wip(booking)", repo.git("log", "-3", "--format=%s"))
        self.assertIn(red_method.encode(), repo.git("show", "-s", "--format=%b", "HEAD~2"))
        self.assertEqual(repo.git("diff", "--cached", "--name-only").strip(), b"README.md")

    def test_code_graph_regenerates_unmergeable_proposal_against_new_head(self):
        repo = self.init_repo()
        self.write_graph_specs({"booking": [], "schedule": []})
        seen = []

        def model(body, *, report_usage=None):
            data = json.loads(json.loads(body)["input"][1]["content"])
            feature = data["specifications"][0]["feature"]
            before = data["files"]["WebApi/Program.cs"]
            seen.append((feature, before))
            result = self.graph_proposal(feature, data)
            result["edits"].append({"op": "replace", "path": "WebApi/Program.cs", "before": before,
                                    "after": f"// {feature}\n"})
            return result

        with patch.object(Responses, "request", side_effect=model), patch.object(code_generation, "verify") as tests, \
                patch.object(code_generation.shutil, "which", return_value="/fake/dotnet"), redirect_stdout(io.StringIO()):
            run_code(self.client, self.docs(), ("inline", ""), SimpleNamespace(jobs=2))
        self.assertCountEqual(seen[:2], [("booking", "// base\n"), ("schedule", "// base\n")])
        self.assertEqual(seen[2:], [("schedule", "// booking\n")])
        self.assertEqual(tests.call_count, 2)
        self.assertEqual(repo.git("show", "HEAD:WebApi/Program.cs"), b"// schedule\n")

    def test_large_cycle_is_assembled_and_repaired_as_one_commit(self):
        repo = self.init_repo()
        start = repo.head()
        spec_paths = self.write_graph_specs({"booking": ["schedule"], "schedule": ["booking"]}, padding=6200)
        self.client.max_context = 20000
        seen = []

        def model(body, *, report_usage=None):
            data = json.loads(json.loads(body)["input"][1]["content"])
            selected, = data["specifications"]
            feature = selected["feature"]
            seen.append(feature)
            result = self.graph_proposal(feature, data)
            if data.get("repair_in_place"):
                self.assertEqual(feature, "schedule")
                self.assertIn("WebApi.Tests/booking.cs", data["available_paths"])
                return {**result, "status": "implement", "edits": [
                    {"op": "replace", "path": "WebApi/schedule.cs", "before": "class schedule {}", "after": "class schedule { }"}]}
            neighbor, = data["cycle_contracts"]
            self.assertNotEqual(feature, neighbor["feature"])
            if feature == "schedule":
                self.assertIn("WebApi/booking.cs", data["available_paths"])
            return result

        def verify_snapshot(checkout, results, methods):
            self.assertTrue((checkout / "WebApi.Tests/booking.cs").is_file())
            self.assertTrue((checkout / "WebApi.Tests/schedule.cs").is_file())
            self.assertCountEqual(methods, ["WebApi.Tests.booking.Works", "WebApi.Tests.schedule.Works"])
            if results.name == "results-0":
                raise VerificationError("Compilation failed", "WebApi/schedule.cs(1,1): error CS1002: ; expected")

        with patch.object(Responses, "request", side_effect=model), \
                patch.object(code_generation, "verify", side_effect=verify_snapshot) as tests, \
                patch.object(code_generation.shutil, "which", return_value="/fake/dotnet"), redirect_stdout(io.StringIO()):
            run_code(self.client, self.docs(), ("inline", "booking"), SimpleNamespace(jobs=2))
        self.assertEqual(seen, ["booking", "schedule", "schedule"])
        self.assertEqual(tests.call_count, 2)
        self.assertEqual(repo.git("rev-list", "--count", f"{start}..HEAD").strip(), b"1")
        self.assertEqual(repo.git("show", "HEAD:WebApi/schedule.cs"), b"class schedule { }\n")
        message = repo.git("log", "-1", "--format=%b").decode().splitlines()
        for feature, spec_path in spec_paths.items():
            identifier = fingerprint(json.loads(spec_path.read_bytes())["spec"])
            readme_path = f"wiki/{feature}/{identifier}/README.md"
            self.assertIn(f"AI-Spec: {feature} {identifier} {readme_path}", message)
            readme = repo.git("show", f"HEAD:{readme_path}").decode()
            self.assertIn(f"### GET /{feature}\n", readme)
            self.assertIn(f"### `{feature}/works`\n", readme)

    def test_code_generation_commits_a_draft_with_open_questions_and_gaps(self):
        repo = self.init_repo()
        head = repo.head()
        feature = "analytics-load"
        records = apply_ingest({"additions": [
            addition("GET /analytics/load returns grouped totals.", feature=feature),
            addition("How are duplicate query fields handled?", feature=feature, category="open"),
        ]}, {}, "contract.md", "origin", 1, 1, "text")
        write_knowledge(self.docs(), {}, records)
        requirement = next(key for key, item in records.items() if item["category"] == "requirements")
        question = next(key for key, item in records.items() if item["category"] == "open")
        gap = "The minute window is unspecified."
        context, _ = spec_context(records, feature, [feature])
        path = self.root / f"docs/specifications/{feature}.json"
        spec = {"version": 1, "feature": feature, "knowledge_hash": knowledge_hash(context), "generator": "test",
                "blockers": [question], "spec": {"title": "Load", "summary": "Report room load", "dependencies": [],
                "rules": [], "decisions": [], "gaps": [gap],
                "contracts": [{"name": "GET /analytics/load", "inputs": [], "outcomes": ["200"], "knowledge": [requirement]}],
                "scenarios": [{"id": "grouped-totals", "given": ["A class"], "when": "Get load", "then": ["Totals"],
                               "knowledge": [requirement]}]}}
        atomic_write(path, json_bytes(spec))
        docs_before = {file: file.read_bytes() for file in (self.root / "docs").rglob("*.json")}
        gap_id = f"{feature}/gap-1"
        choice = "Use a fixed minute window."
        question_text = records[question]["remaining"]

        def model(body, *, report_usage=None):
            request = json.loads(body)
            data = json.loads(request["input"][1]["content"])
            if data["phase"] == "select":
                self.assertEqual(data["catalog"][0]["status"], "draft")
                return {"features": [feature], "reason": "Analytics route"}
            self.assertEqual(data["open_questions"], {f"{feature}/{question}": question_text, gap_id: gap})
            self.assertEqual(data["specifications"], [{"feature": feature, "spec": {
                "title": "Load", "summary": "Report room load", "dependencies": [], "rules": [], "decisions": [],
                "contracts": [{"name": "GET /analytics/load", "inputs": [], "outcomes": ["200"]}],
                "scenarios": [{"id": "grouped-totals", "given": ["A class"], "when": "Get load", "then": ["Totals"]}],
            }}])
            allowed = request["text"]["format"]["schema"]["properties"]["assumptions"]["items"]["properties"]["issue"]["enum"]
            self.assertEqual(set(allowed), {f"{feature}/{question}", gap_id})
            tests = "namespace WebApi.Tests; class LoadTests { void Totals() {} void Window() {} }\n"
            return {"status": "implement", "summary": "Report room load", "read": [], "edits": [
                {"op": "create", "path": "WebApi/Load.cs", "before": "", "after": "class Load {}\n"},
                {"op": "create", "path": "WebApi.Tests/LoadTests.cs", "before": "", "after": tests}],
                "coverage": [{"case": f"{feature}/grouped-totals", "path": "WebApi.Tests/LoadTests.cs",
                              "method": "WebApi.Tests.LoadTests.Totals"},
                             {"case": f"{feature}/fixed-window", "path": "WebApi.Tests/LoadTests.cs",
                              "method": "WebApi.Tests.LoadTests.Window"}],
                "assumptions": [{"issue": gap_id, "choice": choice, "rationale": "This meets the confirmed rate cap."}]}

        source = ("inline", "Реализовать получение загруженности залов")
        with patch.object(Responses, "request", side_effect=model) as api, patch.object(code_generation, "verify") as tests, \
                patch.object(code_generation.shutil, "which", return_value="/fake/dotnet"), redirect_stdout(io.StringIO()):
            run_code(self.client, self.docs(), source, self.args)
            run_code(self.client, self.docs(), source, self.args)
            self.assertEqual(api.call_count, 2)
            tests.assert_called_once()
            self.assertEqual(tests.call_args.args[2], ["WebApi.Tests.LoadTests.Totals", "WebApi.Tests.LoadTests.Window"])
        self.assertEqual(repo.git("rev-list", "--count", f"{head}..HEAD").strip(), b"1")
        self.assertIn(choice, repo.git("log", "-1", "--format=%B").decode())
        self.assertEqual({file: file.read_bytes() for file in (self.root / "docs").rglob("*.json")}, docs_before)

    def test_blocked_cycle_member_is_retried_after_peer_edits(self):
        repo = self.init_repo()
        head = repo.head()
        self.write_graph_specs({"booking": ["schedule"], "schedule": ["booking"]}, padding=6000)
        self.client.max_context = 21000
        calls = []

        def model(body, *, report_usage=None):
            data = json.loads(json.loads(body)["input"][1]["content"])
            specification, = data["specifications"]
            feature = specification["feature"]
            calls.append(feature)
            if feature == "booking" and "WebApi/schedule.cs" not in data["available_paths"]:
                return {"status": "blocked", "summary": "Booking needs the schedule implementation", "read": [],
                        "edits": [], "coverage": [], "assumptions": []}
            return self.graph_proposal(feature, data)

        def verify_group(checkout, results, methods):
            self.assertTrue((checkout / "WebApi/booking.cs").is_file())
            self.assertTrue((checkout / "WebApi/schedule.cs").is_file())
            self.assertCountEqual(methods, ["WebApi.Tests.booking.Works", "WebApi.Tests.schedule.Works"])

        with patch.object(Responses, "request", side_effect=model), \
                patch.object(code_generation, "verify", side_effect=verify_group) as tests, \
                patch.object(code_generation.shutil, "which", return_value="/fake/dotnet"), redirect_stdout(io.StringIO()):
            run_code(self.client, self.docs(), ("inline", ""), self.args)
        self.assertEqual(calls, ["booking", "schedule", "booking"])
        tests.assert_called_once()
        self.assertEqual(repo.git("rev-list", "--count", f"{head}..HEAD").strip(), b"1")

    def test_draft_without_scenarios_can_add_tests_for_confirmed_behavior(self):
        result = {"status": "implement", "summary": "Add load report", "read": [], "assumptions": [],
                  "edits": [{"op": "create", "path": "WebApi.Tests/LoadTests.cs", "before": "", "after": "void Reads() {}\n"}],
                  "coverage": [{"case": "analytics-load/reads", "path": "WebApi.Tests/LoadTests.cs",
                                "method": "WebApi.Tests.LoadTests.Reads"}]}
        issues = {"analytics-load/gap-1": "Ordering on ties is unspecified."}
        _, patch_set = code_generation.check_delivery(result, self.root, [], {}, set(), issues)
        self.assertIn("WebApi.Tests/LoadTests.cs", patch_set)
        with self.assertRaisesRegex(SkillError, "проверить подтверждённое поведение"):
            code_generation.check_delivery({**result, "coverage": []}, self.root, [], {}, set(), issues)

    def test_historical_markdown_response_is_revalidated_without_new_request(self):
        test_path = "WebApi.Tests/GroupClassTests.cs"
        notes = "DataAccessLayer/GroupClassDecisions.md"
        answer = {"status": "implement", "summary": "Cover group classes", "read": [], "assumptions": [],
                  "edits": [{"op": "create", "path": test_path, "before": "", "after": "void Verify() {}"},
                            {"op": "create", "path": notes, "before": "", "after": "# Decisions"}],
                  "coverage": [{"case": "group-class/verify", "path": test_path, "method": "WebApi.Tests.GroupClassTests.Verify"}]}
        context = {"phase": "implement"}

        def old_validation(_):
            raise SkillError(f"Изменение недопустимо для пути {notes}")

        with patch.object(Responses, "request", return_value=answer) as model, redirect_stderr(io.StringIO()):
            with self.assertRaisesRegex(SkillError, "GroupClassDecisions"):
                self.client.ask("generate_code", code_generation.DELIVERY, context, old_validation)
            _, changes = self.client.ask(
                "generate_code", code_generation.DELIVERY, context,
                lambda result: code_generation.check_delivery(result, self.root, [], {}, {"group-class/verify"}, {}),
                reconsider_rejected=True)
            model.assert_called_once()
        self.assertIn(notes, changes)

    def test_generation_repairs_rejected_edit_before_testing(self):
        paths = self.write_graph_specs({"booking": []})
        specs = [json.loads(paths["booking"].read_bytes())]
        request = code_generation.ImplementationRequest(self.client, self.root, [], specs, {}, [])
        seen = []

        def model(body, *, report_usage=None):
            context = json.loads(json.loads(body)["input"][1]["content"])
            seen.append(context)
            reply = self.graph_proposal("booking", context)
            if len(seen) == 1:
                reply["edits"].append({"op": "create", "path": "docs/knowledge.md", "before": "", "after": "# Notes"})
            else:
                self.assertIn("Изменение недопустимо для пути docs/knowledge.md", context["validation_error"])
            return reply

        with patch.object(Responses, "request", side_effect=model) as api:
            proposal, changes = request.generate()
        self.assertEqual(api.call_count, 2)
        self.assertEqual(proposal.reply["status"], "implement")
        self.assertNotIn("docs/knowledge.md", changes)

    def test_global_schema_prohibition_rejects_migration_before_tests(self):
        repo = self.init_repo()
        paths = self.write_graph_specs({"booking": []})
        original = read_knowledge(self.docs())
        knowledge = apply_ingest({"additions": [
            addition("При реализации функциональности нельзя изменять схему БД.", feature="global", category="global"),
        ]}, original, "inline", "schema", 1, 1, "text")
        write_knowledge(self.docs(), original, knowledge)
        specification = json.loads(paths["booking"].read_bytes())
        context, _ = spec_context(knowledge, "booking", ["booking"])
        specification["knowledge_hash"] = knowledge_hash(context)
        atomic_write(paths["booking"], json_bytes(specification))
        migration = "DataAccessLayer/Migrations/AddBookings.cs"

        def model(body, *, report_usage=None):
            data = json.loads(json.loads(body)["input"][1]["content"])
            result = self.graph_proposal("booking", data)
            if "validation_error" in data:
                self.assertIn(migration, data["validation_error"])
                self.assertIn("на существующей схеме", data["validation_error"])
            else:
                result["edits"].append({"path": migration, "op": "create", "before": "", "after": "class AddBookings {}"})
            return result

        def verify_snapshot(checkout, results, methods):
            self.assertFalse((checkout / migration).exists())
            self.assertTrue((checkout / "WebApi/booking.cs").is_file())

        with patch.object(Responses, "request", side_effect=model) as api, \
                patch.object(code_generation, "verify", side_effect=verify_snapshot) as tests, \
                patch.object(code_generation.shutil, "which", return_value="/fake/dotnet"), redirect_stdout(io.StringIO()):
            run_code(self.client, self.docs(), ("inline", ""), self.args)
        self.assertEqual(api.call_count, 2)
        tests.assert_called_once()
        self.assertIn(b"WebApi/booking.cs", repo.git("show", "--format=", "--name-only", "HEAD"))
        self.assertFalse((self.root / migration).exists())

    def test_build_contract_gets_readme_as_reference(self):
        paths = self.write_graph_specs({"test-infrastructure": []})
        item = json.loads(paths["test-infrastructure"].read_bytes())
        item["spec"]["contracts"][0]["name"] = "Сборка и запуск по `README`"
        atomic_write(self.root / "README.md", b"dotnet run --project WebApi\n")
        request = code_generation.ImplementationRequest(self.client, self.root, [], [item], {}, [])
        self.assertEqual(request.initial["README.md"], "dotnet run --project WebApi\n")
        self.assertIn("README.md", request.files)
        self.assertFalse(code_generation.project_file("README.md"))

    def test_oversized_followup_preserves_scenarios_and_prioritizes_requested_full_file(self):
        paths = self.write_graph_specs({"booking": []})
        spec = json.loads(paths["booking"].read_bytes())
        service = "WebApi/BookingService.cs"
        tests = "WebApi.Tests/BookingTests.cs"
        padding = "    // " + "x" * 88 + "\n"
        atomic_write(self.root / service, ("public class BookingService {\n" + padding * 95 + "}\n").encode())
        atomic_write(self.root / tests, ("public class BookingTests {\n    public void Works() {}\n" + padding * 95 + "}\n").encode())
        self.client.max_context = 20000
        request = code_generation.ImplementationRequest(self.client, self.root, [service, tests], [spec], {}, [])
        seen = []

        def model(body, *, report_usage=None):
            self.assertLessEqual(len(body), self.client.max_context)
            context = json.loads(json.loads(body)["input"][1]["content"])
            seen.append(context)
            self.assertEqual(context["specifications"][0]["spec"]["scenarios"][0]["id"], "works")
            reply = {"status": "need_context", "summary": "Need the exact sources", "read": [service, tests],
                     "edits": [], "coverage": [], "assumptions": []}
            if len(seen) == 1:
                return reply
            if len(seen) == 2:
                self.assertIn(service, context["files"])
                self.assertNotIn(tests, context["files"])
                self.assertTrue(any("Works" in line for line in context["reference_excerpts"][tests]))
                return {**reply, "read": [tests]}
            self.assertIn(tests, context["files"])
            return {**reply, "status": "implement", "summary": "Update the acceptance test", "read": [],
                    "edits": [{"op": "replace", "path": tests, "before": "public void Works() {}",
                               "after": "public void Works() { Assert.IsTrue(true); }"}],
                    "coverage": [{"case": "booking/works", "path": tests, "method": "BookingTests.Works"}]}

        with patch.object(Responses, "request", side_effect=model):
            _, changes = request.generate()
        self.assertEqual(len(seen), 3)
        self.assertIn(b"Assert.IsTrue(true);", changes[tests][1])

    def test_mixed_followup_keeps_previous_application_source_over_large_tests(self):
        paths = self.write_graph_specs({"booking": []})
        spec = json.loads(paths["booking"].read_bytes())
        app = "WebApi/BookingService.cs"
        support = "DataAccessLayer/BookingRepository.cs"
        tests = "WebApi.Tests/BookingTests.cs"
        self.client.max_context = 20000
        sources = {app: "public class BookingService {}\n" + "// application\n" * 500,
                   support: "public class BookingRepository {}\n",
                   tests: "public class BookingTests {}\n" + "// test case\n" * 700}
        for name, body in sources.items():
            atomic_write(self.root / name, body.encode())
        request = code_generation.ImplementationRequest(self.client, self.root, sources, [spec], {}, [])
        for repair in (False, True):
            with self.subTest(repair=repair):
                payload = {**request.payload, "context_complete": True, "files": sources, "repair_in_place": repair}
                _, fitted = request.fit_request(request.schema, payload, {support, tests})
                self.assertIn(app, fitted["files"])
                self.assertIn(support, fitted["files"])
                self.assertIn(tests, fitted["reference_excerpts"])

    def test_generation_restores_requested_application_source_after_compaction(self):
        specification = json.loads(self.write_graph_specs({"booking": []})["booking"].read_bytes())
        previous = "WebApi/BookingService.cs"
        latest = "DataAccessLayer/BookingRepository.cs"
        for name in (previous, latest):
            atomic_write(self.root / name, ("public class Booking {}\n" + "// booking source\n" * 550).encode())
        self.client.max_context = 22000
        request = code_generation.ImplementationRequest(self.client, self.root, [previous, latest], [specification], {}, [])
        seen = []

        def model(body, *, report_usage=None):
            self.assertLessEqual(len(body), self.client.max_context)
            context = json.loads(json.loads(body)["input"][1]["content"])
            seen.append(context)
            reply = {"status": "need_context", "summary": "Need exact source", "read": [], "edits": [], "coverage": [],
                     "assumptions": []}
            if len(seen) == 1:
                return {**reply, "read": [previous]}
            if len(seen) == 2:
                self.assertIn(previous, context["files"])
                return {**reply, "read": [latest]}
            if len(seen) == 3:
                self.assertIn(latest, context["files"])
                self.assertNotIn(previous, context["files"])
                return {**reply, "status": "blocked", "summary": "Need the omitted service"}
            self.assertEqual(context["restored_paths"], [previous])
            self.assertIn(previous, context["files"])
            return self.graph_proposal("booking", context)

        with patch.object(Responses, "request", side_effect=model):
            _, changes = request.generate()
        self.assertEqual(len(seen), 4)
        self.assertIn("WebApi.Tests/booking.cs", changes)

    def test_repair_keeps_failing_tests_when_loading_a_large_reference(self):
        specification = json.loads(self.write_graph_specs({"booking": []})["booking"].read_bytes())
        failing = {"WebApi.Tests/LoginTests.cs", "WebApi.Tests/CancellationTests.cs"}
        helper = "WebApi.Tests/WaitlistTests.cs"
        self.client.max_context = 24000
        sources = {name: "public class Tests {}\n" + "// failed fixture\n" * 300 for name in failing}
        sources[helper] = "public class WaitlistTests {}\n" + "// requested fixture\n" * 570
        for name, body in sources.items():
            atomic_write(self.root / name, body.encode())
        request = code_generation.ImplementationRequest(self.client, self.root, sources, [specification], {}, [])
        payload = {**request.payload, "files": sources, "repair_in_place": True, "context_complete": True}
        _, fitted = request.fit_request(request.schema, payload, {helper}, pinned=failing)
        self.assertTrue(failing <= fitted["files"].keys())
        self.assertIn(helper, fitted["reference_excerpts"])

    def test_legacy_receipt_survives_skill_and_wiki_commit(self):
        repo = self.init_repo()
        receipt = self.cache / "receipt.json"
        atomic_write(receipt, json_bytes(repo.head()))
        atomic_write(self.root / ".ai/generate_code.py", b"# generator update\n")
        atomic_write(self.root / "wiki/README.md", b"# AI-Spec\n")
        repo.git("add", "--", ".ai/generate_code.py", "wiki/README.md")
        repo.git("commit", "--only", "-qm", "Update skill and wiki", "--", ".ai/generate_code.py", "wiki/README.md")
        head = repo.head()
        self.assertIsNotNone(code_generation.cached_delivery(receipt, repo, head, repo.project_state(head), []))
        atomic_write(self.root / "WebApi/Program.cs", b"// changed application\n")
        repo.git("commit", "--only", "-qm", "Change application", "--", "WebApi/Program.cs")
        head = repo.head()
        self.assertIsNone(code_generation.cached_delivery(receipt, repo, head, repo.project_state(head), []))

    def test_code_context_selects_related_entities_and_omits_unrelated_sources(self):
        files = {"WebApi/Program.cs": "app.Run();", "WebApi/Controllers/AnalyticsController.cs": "class AnalyticsController {}",
                 "DataAccessLayer/Entities/Class.cs": "class Class { public Enrollment Enrollment { get; set; } }",
                 "DataAccessLayer/Entities/Enrollment.cs": "class Enrollment {}", "DataAccessLayer/Entities/Room.cs": "class Room {}",
                 "WebApi/Auth/LoginRequest.cs": "record LoginRequest(string Email, string Password);",
                 "Common/Caching/RedisCacheService.cs": "class RedisCacheService {}",
                 "DataAccessLayer/Seeding/DatabaseSeeder.cs": (
                     "class DatabaseSeeder {\n"
                     "// unrelated setup\n"
                     "var enrollment = new Enrollment {\n"
                     '    Status = "cancelled",\n'
                     "};\n"
                     "}\n"
                 )}
        for name, body in files.items():
            atomic_write(self.root / name, body.encode())
        specs = [{"feature": "analytics-load", "spec": {"contracts": [{"name": "GET /analytics/load",
                  "inputs": ["roomId"], "outcomes": ["classesCount"]}]}}]
        selected = code_generation.initial_context(self.root, list(files), specs, max_context=120000)
        self.assertEqual(selected, code_generation.initial_context(self.root, list(reversed(files)), specs, max_context=120000))
        self.assertEqual(set(selected), {"WebApi/Program.cs", "WebApi/Controllers/AnalyticsController.cs",
                                         "DataAccessLayer/Entities/Class.cs", "DataAccessLayer/Entities/Enrollment.cs",
                                         "DataAccessLayer/Entities/Room.cs"})
        self.assertEqual(code_generation.seed_references(self.root, sorted(files), selected), {
            "DataAccessLayer/Seeding/DatabaseSeeder.cs": [
                "3: var enrollment = new Enrollment {", '4: Status = "cancelled",', "5: };",
            ],
        })

    def test_code_rebuilds_followup_and_repair_context(self):
        feature = "analytics-load"
        host = "WebApi/Program.cs"
        controller = "WebApi/Controllers/AnalyticsController.cs"
        harness = "WebApi.Tests/TestDatabase.cs"
        seeder = "DataAccessLayer/Seeding/DatabaseSeeder.cs"
        test_path = "WebApi.Tests/AnalyticsTests.cs"
        sources = {host: "app.Run();\n", controller: "class AnalyticsController {}\n",
                   harness: "// fixture\n" * 400, seeder: "// seed\n" * 2100}
        spec = {"feature": feature, "blockers": [], "spec": {"title": "Load", "summary": "Report room load",
                "dependencies": [], "rules": [], "gaps": [], "decisions": [],
                "contracts": [{"name": "GET /analytics/load", "inputs": [], "outcomes": ["200"], "knowledge": ["k-load"]}],
                "scenarios": [{"id": "load", "given": [], "when": "Get load", "then": ["Totals"], "knowledge": ["k-load"]}]}}
        calls = []

        def snapshot(temporary, head):
            for name, body in sources.items():
                atomic_write(temporary / name, body.encode())
            return temporary, sorted(sources)

        def model(body, *, report_usage=None):
            request = json.loads(json.loads(body)["input"][1]["content"])
            calls.append(request)
            base = {"status": "implement", "summary": "Report load", "read": [], "edits": [], "coverage": [], "assumptions": []}
            coverage = [{"case": f"{feature}/load", "path": test_path, "method": "WebApi.Tests.AnalyticsTests.Reads"}]
            if len(calls) == 1:
                self.assertIn(harness, request["files"])
                self.assertNotIn(seeder, request["files"])
                return {**base, "status": "need_context", "read": [seeder]}
            if len(calls) == 2:
                self.assertEqual(request["files"], {**calls[0]["files"], seeder: sources[seeder]})
            else:
                self.assertIn("diagnostic", request)
                self.assertTrue(request["repair_in_place"])
                self.assertNotIn(seeder, request["files"])
                before = f"class AnalyticsController {{{' ' * (len(calls) - 2)}}}"
                self.assertEqual(request["files"][controller], before + "\n")
                return {**base, "edits": [
                    {"op": "replace", "path": controller, "before": before, "after": f"class AnalyticsController {{{' ' * (len(calls) - 1)}}}"}],
                    "coverage": coverage}
            self.assertEqual(request["files"][controller], sources[controller])
            return {**base, "edits": [
                        {"op": "replace", "path": controller, "before": "class AnalyticsController {}", "after": "class AnalyticsController { }"},
                        {"op": "create", "path": test_path, "before": "", "after": "void Reads() {}\n"}],
                    "coverage": coverage}

        repo = Repository(self.root)
        compile_failure = VerificationError("Compilation failed", f"{controller}(1,1): error CS1002: ; expected", stage="compile")
        test_failure = VerificationError("Tests failed", "Expected: <200>. Actual: <500>.", failure_count=3)
        later_compile_failures = [
            VerificationError("Compilation failed", f"{controller}(1,{column}): error CS1002: ; expected", stage="compile")
            for column in (2, 3)
        ]
        later_test_failures = [
            VerificationError("Tests failed", f"Expected: <200>. Actual: <{status}>.", failure_count=count)
            for status, count in ((401, 2), (415, 1))
        ]
        with patch.object(repo, "snapshot", side_effect=snapshot), patch.object(repo, "check_target"), \
                patch.object(repo, "commit", return_value="new-head"), patch.object(Responses, "request", side_effect=model), \
                patch.object(code_generation, "verify", side_effect=[compile_failure, test_failure, *later_compile_failures,
                                                                     *later_test_failures, None]), \
                redirect_stdout(io.StringIO()):
            self.assertEqual(code_generation.deliver(self.client, self.docs(), repo, [spec], {}, "head").head, "new-head")
        self.assertEqual(len(calls), 8)

    def test_compiler_references_identifies_declaration_of_inaccessible_extension(self):
        definition = "DataAccessLayer/Repositories/BookingQueries.cs"
        caller = "WebApi.Tests/BookingTests.cs"
        atomic_write(self.root / definition,
                     b"class BookingQueries {\n    internal static IQueryable<Booking> OnlyBookings(this IQueryable<Booking> values)\n"
                     b"        => values;\n}\n")
        atomic_write(self.root / caller, b"var bookings = db.Bookings.OnlyBookings();\n")
        diagnostic = "WebApi.Tests/BookingTests.cs(1,1): error CS1061: 'DbSet' does not contain a definition for 'OnlyBookings'."
        self.assertEqual(code_generation.compiler_references(self.root, {caller, definition}, diagnostic), [definition])

    def test_blocked_test_repair_loads_implementation_named_in_reply(self):
        handler = "WebApi/Enrollments/CancelBookingHandler.cs"
        definition = "DataAccessLayer/UnitOfWork/ClassCancellationPersistence.cs"
        test = "WebApi.Tests/BookingTests.cs"
        sources = {
            handler: "public Task<int> Handle() => unitOfWork.CancelBookingAsync();\n",
            definition: "public static Task<int> CancelBookingAsync(this IUnitOfWork unitOfWork)\n"
                        + "    => Task.FromResult(0);\n" + "// Existing persistence logic\n" * 240,
            test: "public void Works() { Assert.AreEqual(2, receipt.RefundedVisits); }\n",
        }
        for name, body in sources.items():
            atomic_write(self.root / name, body.encode())
        spec = json.loads(self.write_graph_specs({"booking": []})["booking"].read_bytes())
        coverage = [{"case": "booking/works", "path": test, "method": "BookingTests.Works"}]
        proposal = code_generation.Proposal([spec], {}, {"coverage": coverage, "assumptions": []},
                                            set(), {handler, test})
        self.client.max_context = 24000
        changes = {}
        requests = []

        def model(body, *, report_usage=None):
            context = json.loads(json.loads(body)["input"][1]["content"])
            requests.append(context)
            if len(requests) == 1:
                self.assertIn(handler, context["files"])
                self.assertNotIn(definition, context["files"])
                return {"status": "blocked", "summary": "The implementation of CancelBookingAsync is missing.",
                        "read": [], "edits": [], "coverage": [], "assumptions": []}
            self.assertEqual(context["restored_paths"], [definition])
            self.assertEqual(context["files"][definition], sources[definition])
            self.assertIn(test, context["files"])
            return {"status": "implement", "summary": "Fix the expected refund", "read": [], "coverage": coverage,
                    "assumptions": [], "edits": [{"op": "replace", "path": test,
                                                  "before": "AreEqual(2,", "after": "AreEqual(0,"}]}

        diagnostic = f"BookingTests.Works: {test}:line 1 Expected:<2>. Actual:<0>."
        with patch.object(Responses, "request", side_effect=model):
            code_generation.repair_proposals(self.client, self.root, sources, [proposal], [], changes,
                                             diagnostic, stage="tests")
        self.assertEqual(len(requests), 2)
        self.assertIn(b"AreEqual(0,", changes[test][1])

    def test_test_repair_includes_failure_lines_and_can_request_more_context(self):
        controller = "WebApi/Controllers/BookingController.cs"
        test = "WebApi.Tests/BookingTests.cs"
        other_test = "WebApi.Tests/ScheduleTests.cs"
        seeder = "DataAccessLayer/Seeding/DatabaseSeeder.cs"
        snapshot = "DataAccessLayer/Migrations/ClubDbContextModelSnapshot.cs"
        padding = "    // " + "x" * 88 + "\n"
        sources = {
            controller: "public class BookingController {\n" + padding * 65 + "}\n",
            test: "public class BookingTests {\n" + padding * 68 + "    public void Works() {}\n    public void Passes() {}\n}\n",
            other_test: "public class ScheduleTests {\n" + padding * 35 + '    var booked = response.GetProperty("bookedSeats");\n}\n',
            seeder: "public class DatabaseSeeder {}\n",
            snapshot: "public class ClubDbContextModelSnapshot {}\n",
        }
        for name, body in sources.items():
            atomic_write(self.root / name, body.encode())
        spec = {"feature": "booking", "spec": {"contracts": [{"name": "GET /bookings"}],
                "rules": [], "scenarios": [{"id": "works"}, {"id": "passes"}], "gaps": [], "decisions": []}}
        coverage = [{"case": "booking/works", "path": test, "method": "BookingTests.Works"},
                    {"case": "booking/passes", "path": test, "method": "BookingTests.Passes"}]
        proposal = code_generation.Proposal([spec], {}, {"coverage": coverage, "assumptions": []},
                                            set(), {controller, test})
        diagnostic = f"at BookingTests.Works in {test}:line 70\nat Failure in {other_test}:line 37"
        self.client.max_context = 20500
        changes = {}
        seen = []

        def model(body, *, report_usage=None):
            self.assertLessEqual(len(body), self.client.max_context)
            context = json.loads(json.loads(body)["input"][1]["content"])
            seen.append(context)
            self.assertEqual(context["specifications"][0]["spec"]["scenarios"], [{"id": "works"}])
            self.assertEqual(context["coverage"], coverage)
            self.assertIn(controller, context["files"])
            self.assertNotIn(other_test, context["files"])
            self.assertIn('37: var booked = response.GetProperty("bookedSeats");',
                          context["reference_excerpts"][other_test])
            result = {"summary": "Fix the controller", "assumptions": []}
            if len(seen) == 1:
                return {**result, "status": "need_context", "read": [seeder], "edits": [], "coverage": []}
            self.assertEqual(context["files"][seeder], sources[seeder])
            self.assertEqual(context["context_complete"], len(seen) == 3)
            if len(seen) == 2:
                return {**result, "status": "need_context", "read": [snapshot], "edits": [], "coverage": []}
            self.assertEqual(context["files"][snapshot], sources[snapshot])
            return {**result, "status": "implement", "read": [], "coverage": coverage,
                    "edits": [{"op": "replace", "path": controller, "before": "class BookingController",
                               "after": "sealed class BookingController"}]}

        with patch.object(Responses, "request", side_effect=model):
            code_generation.repair_proposals(self.client, self.root, sources, [proposal], [], changes,
                                             diagnostic, stage="tests")
        self.assertEqual(len(seen), 3)
        self.assertIn(b"sealed class BookingController", changes[controller][1])

    def test_repair_can_focus_on_one_large_test_file(self):
        main_test = "WebApi.Tests/BookingTests.cs"
        other_test = "WebApi.Tests/ScheduleTests.cs"
        sources = {
            main_test: "public void Works() {}\n" + "// booking fixture\n" * 455,
            other_test: "public void Validates() {}\n" + "// schedule fixture\n" * 455,
        }
        for name, body in sources.items():
            atomic_write(self.root / name, body.encode())
        spec = {"feature": "booking", "spec": {"contracts": [], "rules": [], "scenarios": [{"id": "works"}],
                "gaps": [], "decisions": []}}
        coverage = [{"case": "booking/works", "path": main_test, "method": "BookingTests.Works"}]
        proposal = code_generation.Proposal([spec], {}, {"coverage": coverage, "assumptions": []},
                                            set(), {main_test})
        diagnostic = (f"BookingTests.Works: {main_test}:line 1 Failure\n{main_test}:line 15\n"
                      f"ScheduleTests.Validates: {other_test}:line 1 Other failure")
        self.client.max_context = 23000
        changes = {}

        def model(body, *, report_usage=None):
            context = json.loads(json.loads(body)["input"][1]["content"])
            self.assertLessEqual(len(body), self.client.max_context)
            self.assertEqual(context["repair_test_path"], main_test)
            self.assertEqual(context["files"][main_test], sources[main_test])
            self.assertNotIn(other_test, context["diagnostic"])
            return {"status": "implement", "summary": "Fix booking test", "assumptions": [], "read": [],
                    "coverage": coverage, "edits": [{"op": "replace", "path": main_test, "before": "Works() {}",
                                                     "after": "Works() { Assert.IsTrue(true); }"}]}

        with patch.object(Responses, "request", side_effect=model) as ask:
            code_generation.repair_proposals(self.client, self.root, sources, [proposal], [], changes,
                                             diagnostic, stage="tests")
        ask.assert_called_once()
        self.assertIn(b"Assert.IsTrue(true);", changes[main_test][1])

    @unittest.skipIf(os.name == "nt", "POSIX Git hook")
    def test_failed_commit_restores_generated_files_and_index(self):
        repo = self.init_repo()
        initial = repo.head()
        hooks = self.root / "hooks"
        hooks.mkdir()
        hook = hooks / "pre-commit"
        hook.write_bytes(b"#!/bin/sh\nexit 1\n")
        hook.chmod(0o755)
        repo.git("config", "core.hooksPath", str(hooks))
        readme = "wiki/booking/spec-id/README.md"
        with self.assertRaises(SkillError):
            repo.commit(initial, {"WebApi/Program.cs": (b"// base\n", b"// change\n"),
                                  "WebApi/New.cs": (None, b"// new\n"),
                                  readme: (None, b"# Booking\n")}, "feat: change", "cases", self.docs())
        self.assertEqual(repo.head(), initial)
        self.assertEqual((self.root / "WebApi/Program.cs").read_bytes(), b"// base\n")
        self.assertFalse((self.root / "WebApi/New.cs").exists())
        self.assertFalse((self.root / readme).exists())
        self.assertEqual(repo.git("diff", "--cached", "--name-only").strip(), b"README.md")

    def test_dotnet_exit_zero_without_expected_test_is_a_failure(self):
        dotnet = str(self.root / "Local SDK" / "dotnet")
        with patch.object(code_generation.shutil, "which", return_value=dotnet), \
                patch.object(code_generation, "command", return_value=subprocess.CompletedProcess([], 0, b"", b"")) as run:
            with self.assertRaisesRegex(VerificationError, "Tests.Booking.Reserve"):
                verify(self.root, self.root / "reports", ["Tests.Booking.Reserve"])
        self.assertEqual(run.call_args.args[0][0], dotnet)

    def test_failed_trx_exposes_assertion_and_database_error_to_repair(self):
        reports = self.root / "reports"
        reports.mkdir()
        (reports / "failure.trx").write_text(
            '<TestRun><UnitTest id="1"><TestMethod className="WebApi.Tests.MembershipTests" name="Reserve"/></UnitTest>'
            '<UnitTestResult testId="1" outcome="Failed"><Output><ErrorInfo>'
            '<Message>Expected: Conflict. Actual: InternalServerError.</Message>'
            f'<StackTrace>at Reserve in {self.root}/WebApi.Tests/MembershipTests.cs:line 82</StackTrace>'
            '</ErrorInfo><StdOut> ---&gt; Npgsql.PostgresException: 40001: could not serialize access'
            '</StdOut></Output></UnitTestResult></TestRun>', encoding="utf-8")
        output = subprocess.CompletedProcess([], 1, b"  Failed Reserve [911 ms]", b"")
        with patch.object(code_generation.shutil, "which", return_value="/fake/dotnet"), \
                patch.object(code_generation, "command", return_value=output):
            with self.assertRaises(VerificationError) as failure:
                verify(self.root, reports, ["WebApi.Tests.MembershipTests.Reserve"])
            with self.assertRaises(VerificationError) as incomplete:
                verify(self.root, reports, ["WebApi.Tests.MembershipTests.Reserve", "WebApi.Tests.MembershipTests.Missing"])
        self.assertEqual(failure.exception.failed_methods, {"WebApi.Tests.MembershipTests.Reserve"})
        self.assertEqual(incomplete.exception.failed_methods, set())
        self.assertIn("Expected: Conflict. Actual: InternalServerError.", failure.exception.diagnostic)
        self.assertIn("40001: could not serialize access", failure.exception.diagnostic)
        self.assertIn("WebApi.Tests/MembershipTests.cs:line 82", failure.exception.diagnostic)
        self.assertNotIn(str(self.root), failure.exception.diagnostic)

    def test_diagnostic_keeps_late_failures_when_a_test_has_many_data_rows(self):
        reports = self.root / "reports"
        reports.mkdir()
        data_rows = "".join(
            f'<UnitTestResult testId="rows" outcome="Failed"><Output><ErrorInfo>'
            f'<Message>Different row {i}. {"details " * 100}</Message>'
            f'<StackTrace>at Tests.Booking.Reject in {self.root}/WebApi.Tests/Booking.cs:line 82</StackTrace>'
            '</ErrorInfo></Output></UnitTestResult>'
            for i in range(12)
        )
        (reports / "failure.trx").write_text(
            '<TestRun><UnitTest id="rows"><TestMethod className="Tests.Booking" name="Reject"/></UnitTest>'
            '<UnitTest id="end"><TestMethod className="Tests.Waitlist" name="RequiresBody"/></UnitTest>'
            + data_rows +
            '<UnitTestResult testId="end" outcome="Failed"><Output><ErrorInfo><Message>Expected 400. Actual 415.</Message>'
            f'<StackTrace>at Tests.Waitlist.RequiresBody in {self.root}/WebApi.Tests/Waitlist.cs:line 165</StackTrace>'
            '</ErrorInfo></Output></UnitTestResult></TestRun>', encoding="utf-8")
        _, failed = code_generation.read_test_reports(reports)
        diagnostic = code_generation.test_diagnostic(failed, self.root)
        self.assertEqual(diagnostic.count("Tests.Booking.Reject:"), 1)
        self.assertIn("Tests.Waitlist.RequiresBody: WebApi.Tests/Waitlist.cs:line 165 Expected 400. Actual 415.", diagnostic)
        self.assertEqual(diagnostic, code_generation.test_diagnostic(reversed(failed), self.root))


if __name__ == "__main__":
    unittest.main()
