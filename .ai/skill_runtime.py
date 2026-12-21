import argparse
import hashlib
import json
import os
import re
import shutil
import signal
import sqlite3
import subprocess
import sys
import tempfile
import time
from concurrent.futures import CancelledError, ThreadPoolExecutor
from contextlib import contextmanager
from pathlib import Path, PurePosixPath
from threading import Event
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen


MODEL = "gpt-6.2-sol"
RESPONSES_URL = "https://api.openai.com/v1/responses"
BACKENDS = ("auto", "api", "codex")
CODEX_INSTRUCTIONS = ("Выполни один запрос скилла. Используй только переданный JSON и инструкции ниже. "
                      "Верни один JSON по заданной схеме. Для ответа не нужны инструменты, файлы и другие агенты.")
CODEX_AUTH_STORE = 'cli_auth_credentials_store="auto"'
CODEX_CONFIG = (
    CODEX_AUTH_STORE,
    'model_provider="openai"',
    'default_permissions="skill-readonly"',
    'permissions.skill-readonly.filesystem={":minimal"="read", ":workspace_roots"={"."="read"}}',
    'permissions.skill-readonly.network.enabled=false',
    'shell_environment_policy.inherit="none"',
    'web_search="disabled"',
    'mcp_servers={}',
    'project_doc_max_bytes=0',
    'model_reasoning_summary="none"',
)
CODEX_DISABLED_FEATURES = ("apps", "plugins", "hooks", "shell_tool", "unified_exec", "view_image", "browser_use",
                           "browser_use_external", "computer_use", "image_generation", "multi_agent", "multi_agent_v2",
                           "skill_mcp_dependency_install", "memories")
ROOT = Path(__file__).resolve().parents[1]
SLUG = re.compile(r"[a-z][a-z0-9]*(?:-[a-z0-9]+)*\Z")
STRING = {"type": "string"}
INTEGER = {"type": "integer"}
BOOLEAN = {"type": "boolean"}


class SkillError(Exception):
    pass


class RejectedResponse(SkillError):
    def __init__(self, message, result):
        super().__init__(message)
        self.result = result


class CodexUsageLimit(SkillError):
    pass


class OpenAIHTTPError(SkillError):
    def __init__(self, status, code):
        self.status = status
        self.code = code
        super().__init__(f"OpenAI API вернул HTTP {status} {code}".rstrip())


def obj(**fields):
    return {"type": "object", "properties": fields, "required": list(fields), "additionalProperties": False}


def array(items):
    return {"type": "array", "items": items}


def choice(*values):
    return {"type": "string", "enum": list(values)}


def validate(value, schema, path="ответ", *, definitions=None):
    if definitions is None:
        definitions = schema.get("$defs", {})
    if "$ref" in schema:
        schema = definitions[schema["$ref"].removeprefix("#/$defs/")]
    types = {"array": list, "object": dict, "integer": int, "string": str, "boolean": bool}
    kind = schema["type"]
    if type(value) is not types[kind] or ("enum" in schema and value not in schema["enum"]):
        raise SkillError(f"{path}: неверное значение по схеме")
    if kind == "object":
        if set(value) != set(schema["required"]):
            raise SkillError(f"{path}: поля не совпадают со схемой")
        for name, field in schema["properties"].items():
            validate(value[name], field, f"{path}.{name}", definitions=definitions)
    elif kind == "array":
        if not schema.get("minItems", 0) <= len(value) <= schema.get("maxItems", len(value)):
            raise SkillError(f"{path}: неверное число элементов по схеме")
        for index, item in enumerate(value):
            validate(item, schema["items"], f"{path}[{index}]", definitions=definitions)


def compact(value):
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":"))


def fingerprint(value):
    data = value if isinstance(value, bytes) else compact(value).encode()
    return hashlib.sha256(data).hexdigest()


def read_json(path):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return None
    except (ValueError, UnicodeError) as error:
        raise SkillError(f"Некорректный JSON в {path}") from error


def json_bytes(value):
    return (json.dumps(value, ensure_ascii=False, sort_keys=True, indent=2) + "\n").encode()


def atomic_write(path, data, *, mode=None, create=False):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, prefix=".ai-", delete=False) as temporary:
        temp_path = Path(temporary.name)
        try:
            temporary.write(data)
            temporary.close()
            if mode is not None:
                temp_path.chmod(mode)
            if create:
                os.link(temp_path, path)
            else:
                os.replace(temp_path, path)
        finally:
            temp_path.unlink(missing_ok=True)


def path_in(root, relative):
    if not relative or "\\" in relative or any(ord(char) < 32 for char in relative) or (os.name == "nt" and ":" in relative):
        raise SkillError("Недопустимый относительный путь")
    path = PurePosixPath(relative)
    if path.is_absolute() or ".." in path.parts or relative != path.as_posix():
        raise SkillError(f"Недопустимый путь {relative}")
    result = root
    for part in path.parts:
        result = result / part
        if result.is_symlink():
            raise SkillError(f"Символьная ссылка в пути {relative}")
    return result


def file_hash(path):
    return fingerprint(path.read_bytes()) if path.exists() else None


@contextmanager
def exclusive(cache):
    cache.mkdir(parents=True, exist_ok=True)
    connection = sqlite3.connect(cache / "lock.sqlite3", timeout=1)
    try:
        try:
            connection.execute("BEGIN IMMEDIATE")
        except sqlite3.OperationalError as error:
            raise SkillError("Не удалось получить блокировку скиллов. Проверьте параллельные запуски.") from error
        yield
    finally:
        connection.close()


class Documents:
    def __init__(self, root, cache, *, read_only=False):
        self.root = root
        self.journal = cache / "publication.json"
        self.read_only = read_only
        self.pending_view = {}
        self.observed = {}

    def path(self, name):
        if not name.startswith("docs/") or not name.endswith(".json"):
            raise SkillError(f"Недопустимый путь базы знаний {name}")
        return path_in(self.root, name)

    def load(self, name):
        path = self.path(name)
        if name in self.pending_view:
            return self.pending_view[name]["value"]
        try:
            data = path.read_bytes()
        except FileNotFoundError:
            self.observed[name] = None
            return None
        self.observed[name] = fingerprint(data)
        try:
            value = json.loads(data)
        except ValueError as error:
            raise SkillError(f"Некорректный JSON в {name}") from error
        if value is None:
            raise SkillError(f"В {name} ожидается объект или массив JSON")
        return value

    def recover(self):
        pending = read_json(self.journal)
        if pending is None:
            return
        for name, entry in pending.items():
            if file_hash(self.path(name)) not in (entry["before"], fingerprint(json_bytes(entry["value"]))):
                raise SkillError(f"{name} изменился во время записи. Проверьте {self.journal}.")
        if self.read_only:
            self.pending_view = pending
            return
        for name, entry in pending.items():
            path = self.path(name)
            data = json_bytes(entry["value"])
            if file_hash(path) != fingerprint(data):
                atomic_write(path, data)
        self.journal.unlink()

    def ensure_current(self):
        for name, seen in self.observed.items():
            if file_hash(self.path(name)) != seen:
                raise SkillError(f"{name} изменился во время работы. Запустите скилл снова.")

    def publish(self, updates):
        if self.read_only:
            raise SkillError("Для этой команды база знаний доступна только для чтения.")
        self.ensure_current()
        pending = {}
        for name, value in sorted(updates.items()):
            before = file_hash(self.path(name))
            if before != fingerprint(json_bytes(value)):
                pending[name] = {"before": before, "value": value}
        if pending:
            atomic_write(self.journal, json_bytes(pending))
            self.recover()
            self.observed.update({name: fingerprint(json_bytes(entry["value"])) for name, entry in pending.items()})


class Codex:
    def __init__(self, timeout=240, cancelled=None):
        self.timeout = timeout
        self.cancelled = cancelled

    @staticmethod
    def environment():
        allowed = {"PATH", "HOME", "USER", "LOGNAME", "SHELL", "TMPDIR", "TMP", "TEMP", "CODEX_HOME",
                   "LANG", "LC_ALL", "LC_CTYPE", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_RUNTIME_DIR",
                   "SYSTEMROOT", "WINDIR", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "COMSPEC", "PATHEXT", "PROGRAMDATA",
                   "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "all_proxy", "no_proxy",
                   "SSL_CERT_FILE", "SSL_CERT_DIR"}
        return {name: value for name, value in os.environ.items() if name in allowed or name.upper() in allowed}

    @staticmethod
    def run(args, directory, env, *, data=None, timeout=15, cancelled=None):
        with subprocess.Popen(args, cwd=directory, env=env, stdin=subprocess.PIPE if data is not None else subprocess.DEVNULL,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=os.name == "posix") as process:
            started = time.monotonic()
            reported = 0
            interval = 1 if cancelled is not None else 60
            try:
                while True:
                    if cancelled is not None and cancelled.is_set():
                        raise CancelledError()
                    remaining = max(0, timeout - (time.monotonic() - started))
                    try:
                        stdout, stderr = process.communicate(data, timeout=min(interval, remaining))
                        break
                    except subprocess.TimeoutExpired:
                        elapsed = time.monotonic() - started
                        if elapsed >= timeout:
                            raise
                        data = None
                        if elapsed >= reported + 60:
                            print(f"Codex: запрос выполняется {int(elapsed)} с.", file=sys.stderr, flush=True)
                            reported = elapsed
            except (subprocess.TimeoutExpired, KeyboardInterrupt, CancelledError) as error:
                if os.name == "posix":
                    try:
                        os.killpg(process.pid, signal.SIGKILL)
                    except ProcessLookupError:
                        pass
                else:
                    process.kill()
                process.communicate()
                if isinstance(error, (KeyboardInterrupt, CancelledError)):
                    raise
                raise SkillError(f"Codex CLI не завершился за {timeout} с.") from error
            return subprocess.CompletedProcess(args, process.returncode, stdout, stderr)

    def request(self, payload, *, report_usage=None):
        binary = shutil.which("codex")
        if not binary:
            raise SkillError("Codex CLI не найден в PATH. Установите Codex CLI и войдите через codex login.")
        binary = os.path.abspath(binary)
        env = self.environment()
        parent = Path(tempfile.gettempdir()).resolve()
        if os.name == "posix" and (parent.is_relative_to(ROOT) or any((path / ".git").exists() for path in (parent, *parent.parents))):
            parent = Path("/tmp").resolve()
        with tempfile.TemporaryDirectory(prefix="fitness-skill-", dir=parent) as folder:
            directory = Path(folder).resolve()
            if directory.is_relative_to(ROOT) or any((path / ".git").exists() for path in directory.parents):
                raise SkillError("Для Codex нужен временный каталог за пределами Git-репозитория.")
            options = {"cancelled": self.cancelled} if self.cancelled is not None else {}
            status = self.run([binary, "-c", CODEX_AUTH_STORE, "login", "status"], directory, env, **options)
            login = status.stdout + b"\n" + status.stderr
            if status.returncode or not any(line.startswith(b"Logged in using ChatGPT") for line in login.splitlines()):
                raise SkillError("Для режима codex войдите в Codex CLI через ChatGPT командой codex login.")
            instructions = directory / "instructions.md"
            schema = directory / "schema.json"
            output = directory / "answer.json"
            instructions.write_text(
                f"{CODEX_INSTRUCTIONS}\nЦелевой предел ответа вместе с рассуждением: {payload['max_output_tokens']} токенов.\n\n"
                + payload["input"][0]["content"], encoding="utf-8")
            schema.write_bytes(json_bytes(payload["text"]["format"]["schema"]))
            settings = (*CODEX_CONFIG, f'model_reasoning_effort={compact(payload["reasoning"]["effort"])}',
                        f"model_instructions_file={compact(str(instructions))}", f"log_dir={compact(str(directory / 'log'))}")
            args = [binary, "--no-daemon", "--ask-for-approval", "never", "exec", "--ignore-user-config", "--ephemeral",
                    "--skip-git-repo-check", "--cd", str(directory), "--model", payload["model"], "--json", "--color", "never",
                    "--output-schema", str(schema), "--output-last-message", str(output)]
            for setting in settings:
                args.extend(("-c", setting))
            for feature in CODEX_DISABLED_FEATURES:
                args.extend(("--disable", feature))
            result = self.run([*args, "-"], directory, env, data=payload["input"][1]["content"].encode(),
                              timeout=self.timeout, **options)
            self.check_run(result, report_usage=report_usage)
            answer = read_json(output)
            if answer is None:
                raise SkillError("Codex CLI не вернул итоговый JSON по схеме.")
            return answer

    @staticmethod
    def check_run(result, *, report_usage=None):
        failures = []
        completed = False
        for line in result.stdout.splitlines():
            try:
                event = json.loads(line)
            except (ValueError, UnicodeError):
                continue
            if not isinstance(event, dict):
                continue
            kind = event.get("type")
            if kind == "turn.completed":
                completed = True
                if report_usage is not None and isinstance(usage := event.get("usage"), dict):
                    report_usage(usage.get("input_tokens", "?"), usage.get("cached_input_tokens", 0), usage.get("output_tokens", "?"))
            elif kind in ("turn.failed", "error"):
                error = event.get("error")
                message = error.get("message") if isinstance(error, dict) else error or event.get("message")
                if isinstance(message, str):
                    failures.append(message)
            elif kind in ("item.started", "item.completed") and (event.get("item") or {}).get("type") in (
                    "command_execution", "file_change", "mcp_tool_call", "web_search", "collab_tool_call", "image_generation"):
                raise SkillError("Попытка запуска инструмента в изолированной сессии Codex.")
        if result.returncode:
            error_lines = result.stderr.decode(errors="replace").splitlines()
            details = failures[-1] if failures else next((line for line in error_lines if line.startswith(("error:", "Error:"))), "")
            message = " ".join(details.split())[:500]
            if re.search(r"hit your usage limit|usage_limit_reached", message, re.IGNORECASE):
                retry = re.search(r"try again at ([^.]+)", message, re.IGNORECASE)
                note = f" Следующая попытка, по сообщению Codex, после {retry[1]}." if retry else ""
                raise CodexUsageLimit(f"Лимит запросов Codex исчерпан.{note}")
            raise SkillError(f"Codex CLI завершился с кодом {result.returncode}. {message}".rstrip())
        if not completed:
            raise SkillError("Codex CLI не подтвердил завершение запроса.")


class Responses:
    def __init__(self, prompts, cache, *, effort="low", max_output=10000, max_context=120000, refresh=False,
                 backend="auto", codex_timeout=240):
        self.prompts = prompts
        self.cache = cache
        self.effort = effort
        self.max_output = max_output
        self.max_context = max_context
        self.refresh = refresh
        self.backend = backend
        self.codex_timeout = codex_timeout
        self.api_credit_exhausted = False
        self.codex_usage_limit = None
        self.cancelled = None

    @contextmanager
    def request_pool(self, workers):
        pool = ThreadPoolExecutor(max_workers=workers)
        self.cancelled = Event()
        try:
            yield pool
        except BaseException:
            self.cancelled.set()
            raise
        finally:
            pool.shutdown(cancel_futures=True)
            self.cancelled = None

    def prompt(self, skill):
        return (self.prompts / f"{skill}.md").read_text(encoding="utf-8")

    def signature(self, skill, schema):
        return fingerprint([MODEL, self.prompt(skill), schema, self.effort, self.max_output, self.backend])

    def response_path(self, payload, backend):
        if backend == "codex":
            key = fingerprint([payload, CODEX_INSTRUCTIONS, CODEX_CONFIG, CODEX_DISABLED_FEATURES])
            return self.cache / "responses" / f"codex-{key}.json"
        return self.cache / "responses" / f"{fingerprint(payload)}.json"

    def save_request(self, payload, response_path):
        path = self.cache / "request" / response_path.name
        if not path.exists():
            atomic_write(path, json_bytes(payload))
        return path

    @staticmethod
    def log_exchange(backend, request_path, response_path=None, *, usage=None, status=None):
        provider = "Codex" if backend == "codex" else "OpenAI"
        if usage is not None:
            incoming, cached, outgoing = usage
            details = f"вход {incoming}, кэш {cached}, выход {outgoing} токенов"
            if status:
                details += f", {status}"
        else:
            details = status or "ответ"
        paths = str(request_path.resolve())
        if response_path is not None:
            paths += f" {response_path.resolve()}"
        print(f"{provider}: {details} -> {paths}", file=sys.stderr)

    def fetch(self, payload, body, backend, schema, check):
        if self.cancelled is not None and self.cancelled.is_set():
            raise CancelledError()
        if backend == "codex" and self.codex_usage_limit:
            raise CodexUsageLimit(self.codex_usage_limit)
        response_path = self.response_path(payload, backend)
        request_path = self.save_request(payload, response_path)
        usage = None

        def report_usage(incoming, cached, outgoing):
            nonlocal usage
            usage = (incoming, cached, outgoing)

        try:
            if backend == "codex":
                result = Codex(self.codex_timeout, self.cancelled).request(payload, report_usage=report_usage)
            else:
                result = self.request(body, report_usage=report_usage)
        except (SkillError, OSError) as error:
            if isinstance(error, CodexUsageLimit):
                self.codex_usage_limit = str(error)
            self.log_exchange(backend, request_path, usage=usage, status="ошибка запроса")
            raise

        data = json_bytes(result)
        try:
            validate(result, schema)
            checked = check(result)
        except SkillError as error:
            rejected = self.cache / "failures" / response_path.name
            atomic_write(rejected, data)
            self.log_exchange(backend, request_path, rejected, usage=usage, status="ответ отклонён")
            raise RejectedResponse(str(error), result) from error
        atomic_write(response_path, data)
        self.log_exchange(backend, request_path, response_path, usage=usage)
        return checked

    def build_payload(self, skill, schema, context, *, max_output=None, effort=None):
        return {
            "model": MODEL,
            "store": False,
            "input": [{"role": "developer", "content": self.prompt(skill)}, {"role": "user", "content": compact(context)}],
            "reasoning": {"effort": effort or self.effort},
            "max_output_tokens": min(max_output or self.max_output, self.max_output),
            "text": {"format": {"type": "json_schema", "name": skill, "schema": schema, "strict": True}},
        }

    def ask(self, skill, schema, context, check, *, max_output=None, effort=None, cached_schema=None, reconsider_rejected=False):
        payload = self.build_payload(skill, schema, context, max_output=max_output, effort=effort)
        body = compact(payload).encode()
        if len(body) > self.max_context:
            raise SkillError(f"Контекст {len(body)} байт превышает лимит {self.max_context}. "
                             "Сузьте вход или увеличьте --max-context-bytes.")
        selected = self.backend
        if selected == "auto":
            selected = "codex" if self.api_credit_exhausted or not os.environ.get("OPENAI_API_KEY") else "api"
        lookup = (selected, "codex" if selected == "api" else "api") if self.backend == "auto" else (selected,)
        if not self.refresh:
            for candidate in lookup:
                response_path = self.response_path(payload, candidate)
                result = read_json(response_path)
                if result is not None:
                    request_path = self.save_request(payload, response_path)
                    try:
                        validate(result, schema)
                        checked = check(result)
                    except SkillError as error:
                        self.log_exchange(candidate, request_path, response_path, status="кэш отклонён")
                        raise RejectedResponse(str(error), result) from error
                    self.log_exchange(candidate, request_path, response_path, status="локальный кэш")
                    return checked
            if cached_schema is not None:
                previous = {**payload, "text": {"format": {**payload["text"]["format"], "schema": cached_schema}}}
                for candidate in lookup:
                    response_path = self.response_path(previous, candidate)
                    try:
                        result = read_json(response_path)
                        if result is None:
                            continue
                        validate(result, schema)
                        checked = check(result)
                    except SkillError:
                        continue
                    promoted = self.response_path(payload, candidate)
                    self.save_request(payload, promoted)
                    atomic_write(promoted, json_bytes(result))
                    self.log_exchange(candidate, self.save_request(previous, response_path), response_path, status="локальный кэш")
                    return checked
            if reconsider_rejected:
                for candidate in lookup:
                    response_path = self.response_path(payload, candidate)
                    rejected = self.cache / "failures" / response_path.name
                    result = read_json(rejected)
                    if result is None:
                        continue
                    request_path = self.save_request(payload, response_path)
                    try:
                        validate(result, schema)
                        checked = check(result)
                    except SkillError as error:
                        self.log_exchange(candidate, request_path, rejected, status="отклонённый ответ из кэша")
                        raise RejectedResponse(str(error), result) from error
                    atomic_write(response_path, json_bytes(result))
                    self.log_exchange(candidate, request_path, response_path, status="ответ повторно проверен")
                    return checked

        try:
            return self.fetch(payload, body, selected, schema, check)
        except OpenAIHTTPError as error:
            if selected != "api" or self.backend != "auto" or error.status != 429 or error.code != "credit_balance_exhausted":
                raise
            print("API-кредиты исчерпаны. Переключаюсь на Codex CLI для этого запуска.", file=sys.stderr)
            self.api_credit_exhausted = True
            return self.fetch(payload, body, "codex", schema, check)

    @staticmethod
    def request(body, *, report_usage=None):
        key = os.environ.get("OPENAI_API_KEY")
        if not key:
            raise SkillError("Задайте OPENAI_API_KEY для вызова OpenAI Responses API.")
        request = Request(RESPONSES_URL, data=body, headers={"Content-Type": "application/json"}, method="POST")
        request.add_unredirected_header("Authorization", f"Bearer {key}")
        for attempt in range(2):
            try:
                with urlopen(request, timeout=180) as response:
                    result = json.load(response)
                break
            except HTTPError as error:
                with error:
                    try:
                        reason = json.loads(error.read(65536)).get("error", {}).get("code")
                    except (ValueError, AttributeError):
                        reason = None
                delay = error.headers.get("Retry-After", "2")
                if attempt == 0 and error.code == 429 and reason == "rate_limit_exceeded" and delay.isdigit():
                    if int(delay) <= 15:
                        time.sleep(int(delay))
                        continue
                code = reason if isinstance(reason, str) and re.fullmatch(r"[a-z0-9_]{1,64}", reason) else ""
                raise OpenAIHTTPError(error.code, code) from error
            except (URLError, TimeoutError, ValueError) as error:
                raise SkillError(f"Не получен корректный ответ OpenAI API ({type(error).__name__}).") from error

        usage = result.get("usage") or {}
        if usage and report_usage is not None:
            cached = (usage.get("input_tokens_details") or {}).get("cached_tokens", 0)
            report_usage(usage.get("input_tokens", "?"), cached, usage.get("output_tokens", "?"))
        if result.get("status") != "completed":
            reason = (result.get("incomplete_details") or {}).get("reason") or result.get("status")
            suggestion = " Увеличьте --max-output-tokens или сузьте задачу." if reason == "max_output_tokens" else ""
            raise SkillError(f"OpenAI не завершил ответ ({reason}).{suggestion}")
        contents = [part for item in result.get("output", []) if item.get("type") == "message"
                    for part in item.get("content", [])]
        if any(part.get("type") == "refusal" for part in contents):
            raise SkillError("OpenAI отклонил обработку запроса.")
        try:
            return json.loads("".join(part["text"] for part in contents if part.get("type") == "output_text"))
        except (ValueError, KeyError) as error:
            raise SkillError("В ответе OpenAI отсутствует корректный JSON.") from error


def read_input(raw, explicit_file=None):
    if raw == "-" and explicit_file is None:
        return "stdin", sys.stdin.read()
    if explicit_file is not None:
        path = explicit_file.resolve()
    else:
        path = Path(raw)
        try:
            if not raw or "\n" in raw or not path.is_file():
                return "inline", raw
        except (OSError, ValueError):
            return "inline", raw
        path = path.resolve()
    label = path.relative_to(ROOT).as_posix() if path.is_relative_to(ROOT) else path.name
    return label, path.read_text(encoding="utf-8-sig")


def run_cli(skill, handler, description, *, output=10000, effort="low", read_only=False, codex_timeout=240):
    parser = argparse.ArgumentParser(description=description)
    parser.add_argument("input", nargs="?", default="", help="текст, путь к файлу UTF-8 или - для stdin")
    parser.add_argument("--file", type=Path, help="прочитать файл и сообщить об ошибке, если он отсутствует")
    parser.add_argument("--refresh", action="store_true", help="повторить запросы, игнорируя локальный кэш")
    parser.add_argument("--backend", choices=BACKENDS, default=os.environ.get("AI_SKILLS_BACKEND", "auto"),
                        help="способ обращения к модели, по умолчанию auto или AI_SKILLS_BACKEND")
    parser.add_argument("--effort", choices=("low", "medium", "high", "xhigh", "max"), default=effort)
    parser.add_argument("--max-output-tokens", type=int, default=output)
    parser.add_argument("--max-context-bytes", type=int, default=120000)
    parser.add_argument("--codex-timeout", type=int, default=codex_timeout,
                        help="лимит времени одного запроса к Codex в секундах")
    if skill in ("generate_specifications", "generate_code"):
        parser.add_argument("--jobs", type=int, default=2,
                            help="количество параллельных запросов по независимым задачам (по умолчанию %(default)s)")
    if skill == "process_requirements":
        parser.add_argument("--kind", choices=("auto", "text", "code"), default="auto")
    args = parser.parse_args()
    if args.backend not in BACKENDS:
        parser.error("AI_SKILLS_BACKEND должен быть auto, api или codex")
    if args.file is not None and args.input:
        parser.error("используйте позиционный вход или --file")
    if args.max_output_tokens < 16 or args.max_context_bytes < 4096:
        parser.error("минимум 16 выходных токенов и 4096 байт контекста")
    if args.codex_timeout < 1:
        parser.error("--codex-timeout должен быть положительным числом секунд")
    if getattr(args, "jobs", 1) < 1:
        parser.error("--jobs должен быть положительным числом")
    try:
        source = read_input(args.input, args.file)
        cache = path_in(ROOT, ".ai/.cache")
        with exclusive(cache):
            documents = Documents(ROOT, cache, read_only=read_only)
            documents.recover()
            client = Responses(ROOT / ".ai/prompts", cache, effort=args.effort, max_output=args.max_output_tokens,
                               max_context=args.max_context_bytes, refresh=args.refresh, backend=args.backend,
                               codex_timeout=args.codex_timeout)
            handler(client, documents, source, args)
    except (SkillError, OSError, UnicodeError, sqlite3.Error) as error:
        print(f"Ошибка: {error}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        print("Выполнение прервано.", file=sys.stderr)
        return 130
    return 0
