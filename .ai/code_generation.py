import codecs
import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from collections import Counter
from dataclasses import dataclass
from graphlib import TopologicalSorter
from pathlib import Path, PurePosixPath

from knowledge import features, read_knowledge
from skill_runtime import (SLUG, STRING, CodexUsageLimit, RejectedResponse, SkillError, array, atomic_write, choice, compact,
                           fingerprint, json_bytes, obj, path_in, read_json)
from specifications import check_spec, knowledge_hash, load_spec, select_features, spec_context, spec_readme


PROJECTS = {"Common", "DataAccessLayer", "WebApi", "WebApi.Tests"}
TEST_PROJECT = "WebApi.Tests"
SOLUTION = "FitnessClub.sln"
README = "README.md"
EDIT = obj(path=STRING, op=choice("create", "replace"), before=STRING, after=STRING)
COVERAGE = obj(case=STRING, path=STRING, method=STRING)
ASSUMPTION = obj(issue=STRING, choice=STRING, rationale=STRING)
DELIVERY = obj(status=choice("implement", "already_implemented", "need_context", "blocked"), summary=STRING,
               read=array(STRING), edits=array(EDIT), coverage=array(COVERAGE), assumptions=array(ASSUMPTION))
IDENTIFIER = re.compile(r"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)+\Z")
CODE_WORD = re.compile(r"[A-Z]+(?=[A-Z][a-z]|\b)|[A-Z]?[a-z]+")
COMMON_WORDS = frozenset(("and api async before bool change content contract controller feature given get input int "
                          "knowledge long method name namespace new outcome post private protected public query reason "
                          "repository request response return rule scenario string summary test then title type using when with").split())
APPLICATION_SOURCES = ("WebApi/Program.cs", "WebApi/WebApi.csproj", "DataAccessLayer/ClubDbContext.cs",
                       "WebApi/Controllers/BaseApiController.cs", "DataAccessLayer/UnitOfWork/UnitOfWork.cs",
                       "WebApi/Auth/AccessTokenService.cs")
TEST_SOURCES = ("WebApi.Tests/ApiApplicationFactory.cs", "WebApi.Tests/TestDatabase.cs",
                "WebApi.Tests/WebApi.Tests.csproj", "WebApi.Tests/Usings.cs")
SEED_MARKER = re.compile(r"\b(?:(?:Status|CancelledAt|IsCancelled|Role)\s*=|DateTime\.UtcNow)")
SOURCE_DECLARATION = re.compile(r"^(?:namespace\s|(?:public|internal|protected)\s|\[(?:Route|Http\w+)\b)")
SCHEMA_PROHIBITION = re.compile(r"\b(?:(?:нельзя|запрещено)\s+(?:менять|изменять)|не\s+(?:меняй|изменяй))"
                               r"\s+схему\s+(?:бд|базы данных)\b",
                                re.IGNORECASE)


class VerificationError(SkillError):
    def __init__(self, message, diagnostic="", stage="tests", failure_count=None, failed_tests=()):
        super().__init__(message)
        self.diagnostic = diagnostic
        self.stage = stage
        self.failure_count = failure_count
        self.failed_tests = tuple(failed_tests)
        self.failed_methods = {method for method, _ in self.failed_tests}


class ProposalBlocked(SkillError):
    pass


def command(args, directory, *, env=None, timeout=45):
    try:
        return subprocess.run(args, cwd=directory, env=env, capture_output=True, timeout=timeout, check=False)
    except FileNotFoundError as error:
        raise SkillError(f"Команда {args[0]} не найдена.") from error
    except subprocess.TimeoutExpired as error:
        raise SkillError(f"Команда {args[0]} не закончилась за {timeout} с.") from error


def subprocess_env():
    removed = {"OPENAI_API_KEY", "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE"}
    return {name: value for name, value in os.environ.items() if name not in removed}


class Repository:
    def __init__(self, directory, *, preserve_schema=False):
        self.directory = directory
        self.env = subprocess_env()
        self.preserve_schema = preserve_schema

    def git(self, *args, env=None):
        result = command(["git", "--literal-pathspecs", *args], self.directory, env=self.env if env is None else env)
        if result.returncode:
            message = (result.stderr or result.stdout).decode(errors="replace").strip()
            raise SkillError(f"git {args[0]}: {message or result.returncode}")
        return result.stdout

    def head(self):
        return self.git("rev-parse", "HEAD").decode().strip()

    def ensure_available(self):
        if Path(os.fsdecode(self.git("rev-parse", "--show-toplevel").rstrip())).resolve() != self.directory.resolve():
            raise SkillError("Скилл должен находиться в корне Git-репозитория.")
        states = ("MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-merge", "rebase-apply", "sequencer")
        paths = self.git("rev-parse", *(arg for state in states for arg in ("--git-path", state)))
        if any((self.directory / os.fsdecode(path)).exists() for path in paths.splitlines()) or self.git("ls-files", "-u"):
            raise SkillError("Сначала завершите активную операцию Git и разрешите конфликты.")

    def snapshot(self, temporary, head):
        checkout = temporary / "checkout"
        checkout.mkdir()
        env = {**self.env, "GIT_INDEX_FILE": str(temporary / "index")}
        self.git("read-tree", head, env=env)
        self.git("checkout-index", "--all", f"--prefix={checkout.as_posix()}/", env=env)
        files = self.git("ls-tree", "-r", "--name-only", "-z", head).split(b"\0")
        return checkout, sorted(name for entry in files if project_file(name := os.fsdecode(entry)))

    def project_state(self, head):
        state = {}
        for entry in self.git("ls-tree", "-r", "-z", head).split(b"\0"):
            if entry:
                metadata, path = entry.split(b"\t", 1)
                name = os.fsdecode(path)
                if project_file(name) or name == README:
                    state[name] = metadata.decode("ascii")
        return state

    def same_application(self, previous, head):
        if previous == head:
            return True
        if not re.fullmatch(r"[0-9a-f]{40}|[0-9a-f]{64}", previous):
            return False
        try:
            changed = self.git("diff", "--name-only", "-z", "--no-renames", previous, head, "--")
        except SkillError:
            return False
        return all(path.startswith((b".ai/", b"wiki/")) for path in changed.split(b"\0") if path)

    def check_target(self, head, names):
        self.ensure_available()
        if self.head() != head:
            raise SkillError("HEAD изменился во время генерации. Запустите скилл снова.")
        dirty = self.git("status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching", "--", *names)
        if dirty:
            raise SkillError("Изменения генерации пересекаются с локальными или игнорируемыми файлами:\n"
                             + os.fsdecode(dirty).replace("\0", "\n").rstrip())

    def commit(self, head, changes, title, body, documents):
        documents.ensure_current()
        names = sorted(changes)
        self.check_target(head, names)
        originals = {}
        for name, (before, _) in changes.items():
            path = path_in(self.directory, name)
            original = path.read_bytes() if path.exists() else None
            if (before is None) != (original is None) or (original is not None and text_of(original) != text_of(before)):
                raise SkillError(f"{name} изменился после выбора контекста.")
            originals[name] = (original, stat.S_IMODE(path.stat().st_mode) if original is not None else None)

        new = [name for name in names if originals[name][0] is None]
        written = {}
        index_attempted = False
        try:
            for name in names:
                path = path_in(self.directory, name)
                original, mode = originals[name]
                if original is not None and path.read_bytes() != original:
                    raise SkillError(f"{name} изменился во время подготовки коммита.")
                content = encode_like(text_of(changes[name][1]), original)
                written[name] = content
                atomic_write(path, content, mode=mode, create=original is None)
            if new:
                index_attempted = True
                self.git("add", "--intent-to-add", "--", *new)
            self.git("commit", "--only", "-m", title, "-m", body, "--", *names)
        except BaseException:
            if self.head() == head:
                try:
                    if index_attempted:
                        self.git("reset", "-q", head, "--", *new)
                finally:
                    for name, content in written.items():
                        path = path_in(self.directory, name)
                        if not path.is_file() or path.read_bytes() != content:
                            continue
                        original, mode = originals[name]
                        if original is None:
                            path.unlink()
                        else:
                            atomic_write(path, original, mode=mode)
            raise
        return self.head()


def project_file(name):
    path = PurePosixPath(name)
    return (len(path.parts) > 1 and path.parts[0] in PROJECTS and path.suffix in (".cs", ".csproj", ".md")
            and not any(part in ("bin", "obj") or part.startswith(".") for part in path.parts))


def text_of(data):
    return data.decode("utf-8-sig").replace("\r\n", "\n")


def encode_like(text, original):
    if original:
        if b"\r\n" in original and b"\n" not in original.replace(b"\r\n", b""):
            text = text.replace("\n", "\r\n")
        if original.startswith(codecs.BOM_UTF8):
            return text.encode("utf-8-sig")
    return text.encode()


def code_terms(text):
    terms = set()
    for token in CODE_WORD.findall(text):
        word = token.lower()
        if word.endswith(("sses", "ches", "shes", "xes")):
            word = word[:-2]
        elif len(word) > 4 and word.endswith("ies"):
            word = word[:-3] + "y"
        elif word.endswith("s") and not word.endswith(("ss", "us", "is")):
            word = word[:-1]
        if len(word) >= 3 and word not in COMMON_WORDS:
            terms.add(word)
    return terms


def fit_sources(preferred, budget, required=None):
    selected = dict(required or {})
    used = len(compact(selected).encode())
    for name, body in preferred.items():
        if name in selected:
            continue
        cost = len(compact({name: body}).encode()) - 1
        if used + cost <= budget:
            selected[name] = body
            used += cost
    return selected


def implementation_specs(specs):
    result = []
    for item in specs:
        content = {key: value for key, value in item["spec"].items() if key != "gaps"}
        for section in ("contracts", "rules", "scenarios"):
            content[section] = [{key: value for key, value in entry.items() if key != "knowledge"} for entry in content[section]]
        result.append({"feature": item["feature"], "spec": content})
    return result


def initial_context(checkout, names, specs, max_context):
    focus = code_terms(" ".join(item["feature"] for item in specs))
    focus.update(code_terms(" ".join(contract["name"] for item in specs for contract in item["spec"]["contracts"])))
    terms = focus | code_terms(compact(specs))
    sources = {name: text_of(path_in(checkout, name).read_bytes()) for name in sorted(names)
               if not {"Migrations", "Seeding"}.intersection(PurePosixPath(name).parts)}
    matches = {name: code_terms(body) & terms for name, body in sources.items()}
    frequency = Counter(term for found in matches.values() for term in found)
    rare = {term for term, count in frequency.items() if count <= max(2, len(sources) // 4)}

    entities = {name: PurePosixPath(name).stem for name in sources if "Entities" in PurePosixPath(name).parts}
    primary_entities = [name for name, stem in entities.items() if code_terms(stem) & terms]
    related_types = {symbol for name in primary_entities for symbol in re.findall(r"\b[A-Za-z_]\w*\b", sources[name])}
    related_entities = [name for name, stem in entities.items() if stem in related_types and name not in primary_entities]
    relevant_entities = primary_entities + related_entities
    entity_stems = {entities[name] for name in relevant_entities}
    configurations = [name for name in sources if PurePosixPath(name).stem.removesuffix("Configuration") in entity_stems
                      and "Configurations" in PurePosixPath(name).parts]
    preferred = {name: sources[name] for name in (*APPLICATION_SOURCES, *relevant_entities, *TEST_SOURCES, *configurations)
                 if name in sources}
    ranked = {}
    for name, found in matches.items():
        if name in preferred:
            continue
        named = code_terms(PurePosixPath(name).stem)
        score = 8 * len(named & focus) + 4 * len(named & terms) + len(found & rare)
        if score:
            ranked[name] = score + (2 if "Entities" in PurePosixPath(name).parts else 0)
    preferred.update({name: sources[name] for name in sorted(ranked, key=lambda name: (-ranked[name], name))})
    return fit_sources(preferred, min(16500, max_context // 4))


def seed_references(checkout, names, context):
    if not any("Entities" in PurePosixPath(name).parts for name in context):
        return {}
    references = {}
    for name in names:
        if PurePosixPath(name).name != "DatabaseSeeder.cs" or "Seeding" not in PurePosixPath(name).parts:
            continue
        lines = text_of(path_in(checkout, name).read_bytes()).splitlines()
        indexes = {nearby for index, line in enumerate(lines) if SEED_MARKER.search(line)
                   for nearby in range(max(0, index - 1), min(len(lines), index + 2))}
        if indexes:
            references[name] = [f"{index + 1}: {lines[index].strip()}" for index in sorted(indexes)[:40]]
    return references


def source_outline(body):
    lines = [(number, line.strip()) for number, line in enumerate(body.splitlines(), 1) if line.strip()]
    declarations = [(number, line) for number, line in lines if SOURCE_DECLARATION.match(line)]
    return [f"{number}: {line[:150]}" for number, line in (declarations or lines)[:16]]


def application_source(name):
    return ((not name.startswith(f"{TEST_PROJECT}/") or name in TEST_SOURCES)
            and not {"Migrations", "Seeding"}.intersection(PurePosixPath(name).parts))


def method_references(checkout, files, members):
    if not members:
        return []
    symbols = "|".join(map(re.escape, sorted(set(members))))
    declaration = re.compile(rf"^\s*(?:public|internal|private|protected)\s+[^\n;={{]+\b(?:{symbols})\s*\(",
                             re.MULTILINE)
    return [name for name in sorted(files) if name.endswith(".cs")
            and declaration.search(text_of(path_in(checkout, name).read_bytes()))][:8]


def compiler_references(checkout, files, diagnostic):
    members = re.findall(r"does not contain a definition for '([A-Za-z_]\w*)'", diagnostic)
    return method_references(checkout, files, members)


def diagnostic_excerpts(sources, diagnostic):
    excerpts = {}
    for name, body in sources.items():
        matches = re.findall(re.escape(name) + r"(?:\((\d+)[,)]|:line (\d+))", diagnostic)
        if not matches:
            continue
        lines = body.splitlines()
        centers = list(dict.fromkeys(int(compiler or test) for compiler, test in matches))[:8]
        nearby = sorted({line for center in centers
                         for line in range(max(1, center - 5), min(len(lines), center + 5) + 1)})
        if nearby:
            excerpts[name] = [f"{line}: {lines[line - 1].strip()[:200]}" for line in nearby]
    return excerpts


def check_delivery(result, checkout, files, context, expected, open_questions, *, require_test_changes=True,
                   preserve_schema=False):
    status = result["status"]
    if not result["summary"].strip():
        raise SkillError("Генератор не сформулировал результат.")
    if status in ("need_context", "blocked"):
        if result["edits"] or result["coverage"] or result["assumptions"]:
            raise SkillError("Незавершённый результат содержит изменения, покрытие или допущения.")
        if status == "need_context" and (not result["read"] or set(result["read"]) - (set(files) - set(context))):
            raise SkillError("Запрошены отсутствующие или уже переданные исходники.")
        if status == "blocked" and result["read"]:
            raise SkillError("Блокировка содержит запрос исходников.")
        return result, {}
    if result["read"] or (status == "implement") != bool(result["edits"]):
        raise SkillError("Статус генерации не соответствует списку изменений.")

    decided = set()
    for assumption in result["assumptions"]:
        issue = assumption["issue"]
        if issue not in open_questions or issue in decided or not assumption["choice"].strip() or not assumption["rationale"].strip():
            raise SkillError(f"Некорректное или повторное допущение для вопроса {issue}.")
        decided.add(issue)

    changes = {}
    original = {}
    casefolded = {}
    for edit in result["edits"]:
        name = edit["path"]
        path = path_in(checkout, name)
        if not project_file(name) or name.casefold() in casefolded and casefolded[name.casefold()] != name:
            raise SkillError(f"Изменение недопустимо для пути {name}")
        if preserve_schema and "migrations" in PurePosixPath(name.casefold()).parts[:-1]:
            raise SkillError(f"Глобальное требование запрещает менять схему БД. Патч затрагивает {name}. "
                             "Реализуй подтверждённые сценарии на существующей схеме. "
                             "Открытый вопрос о разрешении на миграцию сохраняется.")
        casefolded[name.casefold()] = name
        if edit["op"] == "create":
            if name in changes or path.exists() or edit["before"] or not edit["after"].strip():
                raise SkillError(f"Невозможно создать {name}")
            original[name] = None
            changes[name] = edit["after"].rstrip("\n") + "\n"
        else:
            if name not in context and name not in changes:
                raise SkillError(f"Перед заменой нужен исходный текст {name}")
            if name not in changes:
                original[name] = path.read_bytes()
                changes[name] = text_of(original[name])
            before = edit["before"]
            if not before or changes[name].count(before) != 1 or before == edit["after"]:
                raise SkillError(f"Для замены в {name} нужен единственный точный фрагмент.")
            changes[name] = changes[name].replace(before, edit["after"], 1)
        if not changes[name].strip() or "\r" in changes[name] or "\x00" in changes[name]:
            raise SkillError(f"Повреждённое или пустое содержимое {name}")

    patch = {name: (before, encode_like(changes[name], before)) for name, before in original.items()
             if before is None or text_of(before) != changes[name]}
    draft_features = {issue.split("/", 1)[0] for issue in open_questions}
    covered = set()
    covered_features = set()
    changed_tests = set()
    for item in result["coverage"]:
        name, method, case = item["path"], item["method"], item["case"]
        path = path_in(checkout, name)
        feature, _, case_id = case.partition("/")
        additional = feature in draft_features and len(case_id) <= 64 and SLUG.fullmatch(case_id) is not None
        if (not project_file(name) or path.suffix != ".cs" or PurePosixPath(name).parts[0] != TEST_PROJECT
                or not IDENTIFIER.fullmatch(method) or case in covered or (case not in expected and not additional)):
            raise SkillError(f"Некорректное покрытие приёмочного сценария {case}")
        content = changes.get(name)
        if content is None:
            content = text_of(path.read_bytes()) if name in files else ""
        if not re.search(r"\b" + re.escape(method.rsplit(".", 1)[-1]) + r"\s*\(", content):
            raise SkillError(f"В {name} не найден метод приёмочного теста {method}")
        covered.add(case)
        covered_features.add(feature)
        if name in patch:
            changed_tests.add(name)
    if (expected - covered or draft_features - covered_features
            or (status == "implement" and require_test_changes and not changed_tests)):
        raise SkillError("Нужно покрыть каждый заданный сценарий и проверить подтверждённое поведение каждой черновой спецификации.")
    return result, patch


def read_test_reports(results):
    passed = set()
    failed = []
    for report in sorted(results.glob("*.trx")):
        try:
            tree = ET.parse(report)
        except ET.ParseError as error:
            raise VerificationError(f"Некорректный отчёт MSTest {report.name}") from error
        tests = {}
        for test in tree.findall(".//{*}UnitTest"):
            test_method = test.find("{*}TestMethod")
            if test_method is not None:
                class_name = test_method.attrib["className"].split(",", 1)[0]
                tests[test.attrib["id"]] = f"{class_name}.{test_method.attrib['name']}"
        for item in tree.findall(".//{*}UnitTestResult"):
            method = tests.get(item.get("testId"), item.get("testName", "MSTest"))
            if item.get("outcome") == "Passed":
                passed.add(method)
            elif item.get("outcome") != "NotExecuted":
                failed.append((method, item))
    return passed, failed


def test_diagnostic(failed, checkout):
    failures = {}
    prefixes = (f"{checkout.resolve().as_posix()}/", f"{checkout.as_posix()}/")
    ordered = sorted(failed, key=lambda entry: (entry[0], entry[1].get("testName", ""),
                     entry[1].findtext("{*}Output/{*}ErrorInfo/{*}Message") or ""))
    for method, item in ordered:
        output = item.find("{*}Output")
        if output is None:
            continue
        message = output.findtext("{*}ErrorInfo/{*}Message") or ""
        stack = output.findtext("{*}ErrorInfo/{*}StackTrace") or ""
        if re.search(r"Assembly\s*(?:Initializ|Cleanup)|TestDatabase\.(?:Initialize|Cleanup)Async",
                     message + stack, re.IGNORECASE):
            return ""
        if method in failures:
            continue
        stdout = output.findtext("{*}StdOut") or ""
        exceptions = [line.strip() for line in stdout.splitlines()
                      if re.match(r"^\s*(?:--->\s*)?[\w.]+(?:Exception|Error)(?:\s+\([^)]*\))?:", line)]
        frames = []
        primary = ""
        for line in (stack + "\n" + stdout).replace("\\", "/").splitlines():
            if ".cs:line " in line and any(f"/{project}/" in line for project in PROJECTS):
                source = line.strip().rsplit(" in ", 1)[-1]
                for prefix in prefixes:
                    source = source.removeprefix(prefix)
                frames.append(source)
                if not primary and method in line:
                    primary = source
        if not primary and frames:
            primary = frames[0]
        header = f"{method}: " + (f"{primary} " if primary else "")
        message = re.sub(r'("traceId"\s*:\s*)"[^"]*"', r'\1"<id>"', message)
        failures[method] = (header, " ".join(message.split()) or item.get("outcome", "Failed"), [*exceptions[:3], *frames[:4]])
    limit = 5200
    remaining = limit - sum(len(header) + 1 for header, _, _ in failures.values())
    message_limit = min(700, max(60, remaining // max(1, len(failures))))
    summaries = [header + message[:message_limit] for header, message, _ in failures.values()]
    details = [line for _, _, extra in failures.values() for line in extra]
    selected = []
    for line in dict.fromkeys([*summaries, *details]):
        if len(line) + 1 <= limit:
            selected.append(line)
            limit -= len(line) + 1
    return "\n".join(selected)


def verify(checkout, results, methods):
    dotnet = shutil.which("dotnet")
    if dotnet is None:
        raise SkillError("Для проверки приёмочных тестов нужен dotnet из PATH.")
    env = {**subprocess_env(), "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false"}
    result = command([os.path.abspath(dotnet), "test", SOLUTION, "--nologo", "--logger", "trx",
                      "--results-directory", str(results)], checkout, env=env, timeout=360)
    log = (result.stdout + result.stderr).decode(errors="replace")
    passed, failed = read_test_reports(results)
    if result.returncode or failed:
        compile_errors = sorted(set(re.findall(r"(?m)^.*\berror CS\d+:.*$", log)))
        if compile_errors:
            diagnostic = "\n".join(compile_errors).replace(f"{checkout.resolve()}/", "")[:3500]
        elif failed:
            diagnostic = test_diagnostic(failed, checkout)
        elif not re.search(r"Assembly\s*Initializ|RedisConnectionException|NpgsqlException", log, re.IGNORECASE):
            diagnostic = "\n".join(sorted(set(re.findall(r"(?m)^\s*Failed [\w.]+\s*\[[^\]\n]+\]\s*$", log))))[:3500]
        else:
            diagnostic = ""
        details = diagnostic + "\n\n" if diagnostic else ""
        failed_methods = {method for method, item in failed if item.get("outcome") == "Failed"}
        confirmed_failures = failed if (diagnostic and not compile_errors and set(methods) <= passed | failed_methods
                                        and all(item.get("outcome") == "Failed" for _, item in failed)) else ()
        raise VerificationError(f"dotnet test завершился с кодом {result.returncode}.\n{details}{log[-4500:].strip()}",
                                diagnostic, stage="compile" if compile_errors else "tests",
                                failure_count=len(failed) if failed else None, failed_tests=confirmed_failures)
    if missing := set(methods) - passed:
        raise VerificationError("В результатах dotnet test не найдены успешные приёмочные тесты: " + ", ".join(sorted(missing)),
                                "Проверьте тестовые атрибуты и полные имена методов: " + ", ".join(sorted(missing)))


def delivery_waves(selected, dependencies):
    def reachable(feature):
        found = set()
        pending = [feature]
        while pending:
            current = pending.pop()
            if current not in found:
                found.add(current)
                pending.extend((set(dependencies[current]) & selected) - found)
        return found

    closure = {feature: reachable(feature) for feature in sorted(selected)}
    groups = {tuple(sorted(peer for peer in reach if feature in closure[peer])) for feature, reach in closure.items()}
    owners = {feature: group for group in groups for feature in group}
    graph = {group: sorted({owners[dependency] for feature in group for dependency in dependencies[feature]
                            if dependency in owners and owners[dependency] != group}) for group in sorted(groups)}
    order = TopologicalSorter(graph)
    order.prepare()
    while order.is_active():
        ready = sorted(order.get_ready())
        yield ready
        order.done(*ready)


def scenario_ids(specs):
    return {f"{item['feature']}/{case['id']}" for item in specs for case in item["spec"]["scenarios"]}


def contract_reference(item):
    spec = implementation_specs([item])[0]["spec"]
    return {"feature": item["feature"], "entrypoints": [contract["name"] for contract in spec["contracts"]],
            "signature": fingerprint([spec[key] for key in ("contracts", "rules", "decisions")])}


@dataclass
class Proposal:
    specs: list
    questions: dict
    reply: dict
    paths: set
    edited: set


@dataclass
class DeliveryResult:
    head: str
    paths: set
    methods: set
    failed_methods: set


class ImplementationRequest:
    def __init__(self, client, checkout, files, specs, questions, prerequisites, peers=(), *, preserve_schema=False):
        self.client = client
        self.checkout = checkout
        self.files = sorted(files)
        self.specs = specs
        self.questions = questions
        self.preserve_schema = preserve_schema
        self.expected = scenario_ids(specs)
        self.label = ", ".join(item["feature"] for item in specs)
        self.paths = set()
        self.last_full_sources = set()
        if questions:
            assumptions = array(obj(**{**ASSUMPTION["properties"], "issue": choice(*sorted(questions))}))
        else:
            assumptions = {**DELIVERY["properties"]["assumptions"], "maxItems": 0}
        self.schema = obj(**{**DELIVERY["properties"], "assumptions": assumptions})
        self.schema["description"] = (
            "Полные исходники для правок находятся в files. reference_excerpts содержат выдержки для справки. "
            "Запрашивай полный файл из выдержек, только если нужных сведений в ней нет. "
            "Уже переданные файлы остаются в контексте при догрузке."
        )
        projected = implementation_specs(specs)
        self.initial = initial_context(checkout, self.files, projected, client.max_context)
        if any("readme" in contract["name"].casefold() for item in projected for contract in item["spec"]["contracts"]):
            readme = path_in(checkout, README)
            if readme.is_file():
                self.files = sorted({*self.files, README})
                self.initial[README] = text_of(readme.read_bytes())
                self.schema["description"] += (
                    " README.md доступен для справки о штатной сборке и запуске."
                    " Проверки приложения используют существующую тестовую фикстуру."
                )
        self.excerpts = seed_references(checkout, self.files, self.initial)
        self.payload = {"phase": "implement", "specifications": projected, "open_questions": questions,
                        "available_paths": self.files}
        if prerequisites:
            self.payload["prerequisite_contracts"] = prerequisites
            self.schema["description"] += " prerequisite_contracts перечисляет уже обработанные зависимости и их точки входа."
        if peers:
            self.payload["cycle_contracts"] = peers
            self.schema["description"] += (
                " cycle_contracts перечисляет соседние части одной группы, которые будут проверены вместе. "
                "Реализуй только переданную спецификацию. В сквозных сценариях используй реальные контракты группы."
            )

    def fit_request(self, schema, payload, requested, diagnostic_lines=None, *, pinned=()):
        wire = self.client.build_payload("generate_code", schema, payload)

        def size():
            wire["input"][1]["content"] = compact(payload)
            return len(compact(wire).encode())

        limit = self.client.max_context
        if size() <= limit:
            return schema, payload

        schema = {**schema, "description": schema["description"] + (
            " При ограниченном контексте часть исходников приведена в reference_excerpts."
            " Для правок используй полные тексты из files. Запроси полный файл, если он нужен для правки."
        )}
        wire["text"]["format"]["schema"] = schema
        sources = payload["files"]
        files = {}
        references = dict(payload.get("reference_excerpts", {}))
        payload = {**payload, "files": files, "reference_excerpts": references}
        application = {name for name in sources if application_source(name)}
        repair = payload.get("repair_in_place")
        focused = (payload.get("context_complete") or repair) and requested.isdisjoint(application)
        priority = set()
        if focused or payload.get("restored_paths") or payload.get("compiler_references"):
            priority = requested
        elif repair:
            priority = requested & application
        pinned = {*pinned, payload.get("repair_test_path")}
        order = sorted(sources, key=lambda name: (
            name not in pinned, name not in priority, name not in application, name in self.initial and name not in requested,
            name not in requested, name,
        ))

        base_size = size()
        excerpt_limit = base_size + min(10000, max(0, limit - base_size) // 5)
        diagnostic_lines = diagnostic_lines or {}
        for name in sorted(reversed(order), key=lambda name: name not in diagnostic_lines):
            outline = list(diagnostic_lines[name]) if name in diagnostic_lines else source_outline(sources[name])
            if outline:
                references[name] = outline
                while outline and size() > excerpt_limit:
                    outline.pop()
                if not outline:
                    del references[name]

        for name in order:
            excerpt = references.pop(name, None)
            files[name] = sources[name]
            if size() > limit:
                del files[name]
                if excerpt:
                    references[name] = excerpt
        return schema, payload

    def ask(self, sources, extra, stage, *, require_test_changes=True, requested=(), diagnostic_lines=None, pinned=()):
        payload = {**self.payload, **extra, "files": sources}
        excerpts = {**self.excerpts, **(diagnostic_lines or {})}
        references = {name: lines for name, lines in excerpts.items() if name not in sources}
        if references:
            payload["reference_excerpts"] = references
        schema = self.schema
        if not require_test_changes:
            schema = {**schema, "description": schema["description"] + (
                " repair_in_place означает, что все предыдущие правки уже применены. "
                "Верни только исправления относительно переданных исходников. "
                "Сохрани ожидаемое поведение и привяжи все сценарии этой спецификации к рабочим тестам."
            )}
            if diagnostic_lines:
                schema["description"] += (
                    " Сверяй упавшие проверки по строкам из диагностики и выдержкам вокруг них."
                    " Сохраняй ожидаемое поведение ранее проверенных спецификаций."
                    " Если для исправления необходим полный исходник, запроси его через need_context."
                )

        def submit(schema, payload, stage, *, reconsider_rejected=False):
            schema, payload = self.fit_request(schema, payload, set(requested), diagnostic_lines, pinned=pinned)
            full = payload["files"]
            excerpts = payload.get("reference_excerpts", {})
            self.last_full_sources = set(full)
            self.paths.update(full)
            self.paths.update(excerpts)
            print(f"{self.label}: {stage}, исходников {len(full)} из {len(self.files)}, "
                  f"выдержек {len(excerpts)}, контекст {len(compact(payload).encode())} байт.", file=sys.stderr)

            def check(answer):
                return check_delivery(answer, self.checkout, self.files, full, self.expected, self.questions,
                                      require_test_changes=require_test_changes, preserve_schema=self.preserve_schema)

            return self.client.ask("generate_code", schema, payload, check, reconsider_rejected=reconsider_rejected)

        try:
            return submit(schema, payload, stage, reconsider_rejected=True)
        except RejectedResponse as error:
            correction = {**payload, "validation_error": str(error)[:1000]}
            rejected = {"rejected_response": error.result}
            if len(compact([correction, rejected]).encode()) < self.client.max_context * 0.75:
                correction.update(rejected)
            guidance = {**schema, "description": schema["description"] + (
                " Ответ с validation_error не был применён. Исправь нарушение и верни полный ответ на этот запрос."
                " Для заметок, требуемых спецификацией, допускается Markdown в каталогах проектов."
            )}
            print(f"{self.label}: исправление отклонённого ответа. {error}", file=sys.stderr)
            return submit(guidance, correction, "исправление ответа")

    def generate(self):
        context = self.initial
        requested_paths = set()
        reply, patch = self.ask(context, {}, "генерация")
        for follow_up in range(2):
            if reply["status"] != "need_context":
                break
            requested = {name: text_of(path_in(self.checkout, name).read_bytes()) for name in sorted(set(reply["read"]))}
            requested_paths.update(requested)
            context = {**context, **requested}
            reply, patch = self.ask(context, {"context_complete": follow_up == 1}, "уточнение исходников", requested=requested)
        if reply["status"] in ("blocked", "need_context"):
            omitted = {name for name in requested_paths - self.last_full_sources if application_source(name)}
            if omitted:
                restored = omitted | set(reply["read"])
                needed = {name: text_of(path_in(self.checkout, name).read_bytes()) for name in sorted(restored - set(context))}
                extra = {"context_complete": True, "restored_paths": sorted(restored)}
                if self.preserve_schema:
                    extra["storage_constraint"] = (
                        "Сохрани схему БД. Временный способ хранения в соседней части группы можно заменить, "
                        "если этого требует атомарность. Сохрани публичные контракты и приёмочные сценарии группы."
                    )
                reply, patch = self.ask({**context, **needed}, extra, "восстановление сокращённого контекста",
                                       requested=restored)
        return self.proposal(reply), patch

    def proposal(self, reply):
        if reply["status"] in ("blocked", "need_context"):
            raise ProposalBlocked(f"{self.label}. {reply['summary']}")
        return Proposal(self.specs, self.questions, reply, self.paths, {edit["path"] for edit in reply["edits"]})


def apply_changes(checkout, changes, patch):
    for name, (before, data) in patch.items():
        path = path_in(checkout, name)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        changes[name] = (changes.get(name, (before, None))[0], data)


def undo_changes(checkout, changes):
    for name, (before, _) in changes.items():
        path = path_in(checkout, name)
        if before is None:
            path.unlink()
        else:
            path.write_bytes(before)
    changes.clear()


def generate_proposals(client, checkout, files, specs, questions, prerequisites, changes, *, preserve_schema=False):
    split = len(specs) > 1 and len(compact(implementation_specs(specs)).encode()) > client.max_context // 2
    batches = [[item] for item in specs] if split else [specs]
    contracts = [contract_reference(item) for item in specs] if split else []
    if split:
        print(f"{', '.join(item['feature'] for item in specs)}: генерация по частям с общей проверкой.", file=sys.stderr)
    proposals = []
    revision = 0
    pending = [(batch, None, None) for batch in batches]
    while pending:
        deferred = []
        for batch, last_revision, previous_error in pending:
            if last_revision == revision:
                deferred.append((batch, last_revision, previous_error))
                continue
            batch_features = {item["feature"] for item in batch}
            scope = {key: value for key, value in questions.items() if key.split("/", 1)[0] in batch_features}
            peers = [contract for contract in contracts if contract["feature"] not in batch_features]
            request = ImplementationRequest(client, checkout, set(files) | changes.keys(), batch, scope, prerequisites, peers,
                                            preserve_schema=preserve_schema)
            try:
                proposal, patch = request.generate()
            except ProposalBlocked as error:
                if not split:
                    raise
                print(f"{request.label}: откладываю до изменения соседних частей группы.", file=sys.stderr)
                deferred.append((batch, revision, error))
                continue
            apply_changes(checkout, changes, patch)
            proposals.append(proposal)
            if patch:
                revision += 1
        if deferred and all(last_revision == revision for _, last_revision, _ in deferred):
            raise deferred[0][2]
        pending = deferred
    return proposals


def prepare_delivery(client, repo, specs, questions, head, prerequisites):
    with tempfile.TemporaryDirectory(prefix="fitness-ai-plan-") as folder:
        checkout, files = repo.snapshot(Path(folder), head)
        return generate_proposals(client, checkout, files, specs, questions, prerequisites, {},
                                  preserve_schema=repo.preserve_schema)


def repair_proposals(client, checkout, files, proposals, prerequisites, changes, diagnostic, *, stage, preserve_schema=False,
                     inspect_definitions=False, final_test_attempt=False):
    diagnostic_paths = diagnostic.replace("\\", "/")
    available = set(files) | changes.keys()
    testing = stage == "tests"
    focus = ""
    failing_tests = []
    if testing:
        failing_tests = sorted(name for name in available if name.startswith(f"{TEST_PROJECT}/")
                               and name.endswith(".cs") and name in diagnostic_paths)
        if (len(failing_tests) > 1
                and sum(path_in(checkout, name).stat().st_size for name in failing_tests) > client.max_context // 2):
            focus = max(failing_tests, key=diagnostic_paths.count)
            diagnostic = diagnostic_paths = "\n".join(line for line in diagnostic_paths.splitlines() if focus in line)
    owner = next((proposal for proposal in reversed(proposals)
                  if any(name in diagnostic_paths for name in proposal.edited)), proposals[-1])
    definitions = compiler_references(checkout, available, diagnostic) if inspect_definitions else []
    repair_names = owner.edited | {name for name in available if name in diagnostic_paths} | set(definitions)
    needed = {name: text_of(path_in(checkout, name).read_bytes()) for name in sorted(repair_names)}
    request = ImplementationRequest(client, checkout, available, owner.specs, owner.questions, prerequisites,
                                    preserve_schema=preserve_schema)
    excerpts = diagnostic_excerpts(needed, diagnostic_paths) if testing else None
    if testing:
        failing_cases = {item["case"] for item in owner.reply["coverage"] if item["method"] in diagnostic}
        for item in request.payload["specifications"]:
            item["spec"]["scenarios"] = [case for case in item["spec"]["scenarios"]
                                         if f"{item['feature']}/{case['id']}" in failing_cases]
        request.schema["description"] += (
            " При исправлении тестов specifications.scenarios содержит сценарии упавших тестов."
            " Сохрани все исходные привязки из coverage, включая прошедшие сценарии."
        )
    if final_test_attempt:
        request.schema["description"] += (
            " Проверь, не повлияли ли данные, созданные недавно исправленными тестами, на соседние сценарии."
            " Изолируй временные записи тестов или удаляй их при завершении."
        )
    extra = {"repair_in_place": True, "coverage": owner.reply["coverage"],
             "assumptions": owner.reply["assumptions"], "context_complete": not testing, "diagnostic": diagnostic}
    if focus:
        extra["repair_test_path"] = focus
        request.schema["description"] += (
            " repair_test_path задаёт участок проверки для этого исправления."
            " Исправь указанные сбои и связанный код. Остальные упавшие тесты будут обработаны после повторной проверки."
        )
    if definitions:
        extra["compiler_references"] = definitions
        request.schema["description"] += (
            " compiler_references перечисляет файлы с найденными объявлениями символов из ошибок компилятора."
            " Проверь пространство имён и доступность объявлений для проекта, который использует эти символы."
        )
    budget = min(20500, client.max_context // 4)
    sources = fit_sources(request.initial, max(budget // 3, budget - len(compact(extra).encode())), needed)
    affected = {name for name in repair_names if name in diagnostic_paths} | set(definitions)
    if testing:
        affected = {name for name in affected | owner.edited if application_source(name)}
    if focus:
        affected = {focus}
    reply, patch = request.ask(sources, extra, "исправление", require_test_changes=False,
                               requested=affected, diagnostic_lines=excerpts)
    pinned = failing_tests if len(failing_tests) > 1 and not focus and set(failing_tests) <= request.last_full_sources else ()
    previous_requests = set()
    for follow_up in range(2):
        if reply["status"] != "need_context":
            break
        additional = {name: text_of(path_in(checkout, name).read_bytes()) for name in sorted(set(reply["read"]))}
        previous_requests.update(additional)
        selected = previous_requests
        if not any(application_source(name) for name in additional):
            selected = {name for name in previous_requests if not application_source(name)}
        sources = {**sources, **additional}
        reply, patch = request.ask(sources, {**extra, "context_complete": follow_up == 1},
                                   "уточнение исходников для исправления", require_test_changes=False,
                                   requested=selected, diagnostic_lines=excerpts, pinned=pinned)
    if testing and reply["status"] in ("need_context", "blocked"):
        requested = set(reply["read"])
        restored = requested.intersection(failing_tests, sources)
        if reply["status"] == "blocked":
            members = re.findall(r"\b[A-Z][A-Za-z0-9_]*\b", reply["summary"])
            candidates = {name for name in available - request.last_full_sources if application_source(name)}
            requested = restored = set(method_references(checkout, candidates, members))
        if restored:
            additional = {name: text_of(path_in(checkout, name).read_bytes())
                          for name in sorted(requested - sources.keys())}
            reply, patch = request.ask(
                {**sources, **additional}, {**extra, "context_complete": True, "restored_paths": sorted(requested)},
                "восстановление исходников для исправления", require_test_changes=False,
                requested=requested, diagnostic_lines=excerpts, pinned={*pinned, *restored},
            )
    assumptions = {item["issue"]: item for item in [*owner.reply["assumptions"], *reply["assumptions"]]}
    reply = {**reply, "assumptions": list(assumptions.values())}
    replacement = request.proposal(reply)
    replacement.paths.update(owner.paths)
    replacement.edited.update(owner.edited)
    apply_changes(checkout, changes, patch)
    return [replacement if proposal is owner else proposal for proposal in proposals]


def deliver(client, documents, repo, specs, open_questions, head, *, prerequisites=(), prepared=None, prior_methods=(),
            known_failures=()):
    group = [item["feature"] for item in specs]
    prior_methods = set(prior_methods)
    known_failures = set(known_failures)
    prior_passed = prior_methods - known_failures
    with tempfile.TemporaryDirectory(prefix="fitness-ai-") as folder:
        temporary = Path(folder)
        checkout, files = repo.snapshot(temporary, head)
        changes = {}
        if prepared is not None:
            try:
                for proposal in prepared:
                    _, patch = check_delivery(proposal.reply, checkout, set(files) | changes.keys(), proposal.paths,
                                              scenario_ids(proposal.specs), proposal.questions,
                                              preserve_schema=repo.preserve_schema)
                    apply_changes(checkout, changes, patch)
            except SkillError:
                undo_changes(checkout, changes)
                print(f"{', '.join(group)}: правки пересеклись с предыдущим коммитом, обновляю запрос.", file=sys.stderr)
                prepared = None
        proposals = (prepared if prepared is not None
                     else generate_proposals(client, checkout, files, specs, open_questions, prerequisites, changes,
                                             preserve_schema=repo.preserve_schema))

        repaired = set()
        repairs_by_stage = Counter()
        previous_test_failures = None
        draft = None
        repair_error = None
        attempt = 0
        while True:
            if changes:
                repo.check_target(head, sorted(changes))
            methods = {item["method"] for proposal in proposals for item in proposal.reply["coverage"]}
            print(f"{', '.join(group)}: запуск приёмочных тестов через dotnet test.", file=sys.stderr)
            try:
                verify(checkout, temporary / f"results-{attempt}", sorted(methods | prior_methods))
            except VerificationError as error:
                failed_methods = error.failed_methods
                unexpected = failed_methods - (known_failures - methods)
                if failed_methods and not unexpected:
                    draft = None
                    break
                failing_tests = [(method, item) for method, item in error.failed_tests if method in unexpected]
                diagnostic = (test_diagnostic(failing_tests, checkout) if failed_methods - unexpected else error.diagnostic)
                diagnostic = diagnostic.replace(f"{checkout.resolve()}/", "").replace(f"{checkout}/", "").strip()
                if unexpected and unexpected <= methods - prior_passed:
                    draft = (proposals, changes.copy(), failed_methods, diagnostic)
                failure = (error.stage, diagnostic)
                limit = 2 if error.stage == "compile" else max(2, len(proposals) + 1)
                final_test_attempt = False
                if error.stage == "tests":
                    repairs_by_stage["compile"] = 0
                    failure_count = len(failing_tests) or error.failure_count
                    final_test_attempt = (repairs_by_stage["tests"] == limit and previous_test_failures is not None
                                          and failure_count is not None and failure_count < previous_test_failures)
                    previous_test_failures = failure_count
                if (repairs_by_stage[error.stage] >= limit and not final_test_attempt) or not diagnostic or failure in repaired:
                    if draft is None:
                        raise
                    break
                repaired.add(failure)
                repairs_by_stage[error.stage] += 1
                try:
                    proposals = repair_proposals(client, checkout, files, proposals, prerequisites, changes, diagnostic,
                                                 stage=error.stage, preserve_schema=repo.preserve_schema,
                                                 inspect_definitions=error.stage == "compile" and repairs_by_stage["compile"] > 1,
                                                 final_test_attempt=final_test_attempt)
                except SkillError as error:
                    if draft is None:
                        raise
                    repair_error = str(error)
                    break
                attempt += 1
            else:
                draft = None
                failed_methods = set()
                break

        if draft is not None:
            proposals, changes, failed_methods, diagnostic = draft
        coverage = [item for proposal in proposals for item in proposal.reply["coverage"]]
        methods = {item["method"] for item in coverage}
        paths = {item["path"] for item in coverage} | changes.keys()
        paths.update(name for proposal in proposals for name in proposal.paths)
        paths.update(name for name in files if name.endswith(".csproj"))
        patch = {name: edit for name, edit in changes.items() if edit[0] != edit[1]}
        notes = [f"{item['issue']} — {item['choice']} ({item['rationale']})"
                 for proposal in proposals for item in proposal.reply["assumptions"]]
        manual_tests = [f"{item['case']} — {item['method']}" for item in coverage if item["method"] in failed_methods]
        manual_review = "Красные тесты для ручной проверки\n" + "\n".join(manual_tests) if manual_tests else ""
        if not patch:
            if repo.head() != head:
                raise SkillError("HEAD изменился во время проверки. Запустите скилл снова.")
            documents.ensure_current()
            if not manual_review:
                print(f"{', '.join(group)}: код и приёмочные сценарии уже есть, тесты прошли.")
            if notes:
                print("Допущения по открытым вопросам\n" + "\n".join(notes))
            commit = head
        else:
            summary = ("Реализовать " + ", ".join(group) if len(proposals) > 1
                       else " ".join(proposals[0].reply["summary"].split()))[:150]
            decisions = [f"{item['feature']}/{decision['open_id']} — {decision['choice']} ({decision['rationale']})"
                         for item in specs for decision in item["spec"]["decisions"]]
            paragraphs = ["Приёмочные сценарии: " + ", ".join(sorted(scenario_ids(specs)))]
            if decisions:
                paragraphs.append("Принятые решения\n" + "\n".join(decisions))
            if notes:
                paragraphs.append("Допущения по открытым вопросам\n" + "\n".join(notes))
            if manual_review:
                paragraphs.append(manual_review)
            trailers = []
            for item in specs:
                feature = item["feature"]
                identifier, name, content = spec_readme(feature, item["spec"])
                if not path_in(checkout, name).is_file():
                    patch[name] = (None, content)
                trailers.append(f"AI-Spec: {feature} {identifier} {name}")
            paragraphs.append("\n".join(trailers))
            kind = "wip" if manual_review else "feat"
            commit = repo.commit(head, patch, f"{kind}({group[0]}): {summary}", "\n\n".join(paragraphs), documents)
            print(f"{commit[:12]} {', '.join(group)}: {summary}")
        if manual_review:
            print(manual_review + "\n" + diagnostic, file=sys.stderr)
            if repair_error:
                print(f"Автоматическое исправление остановилось. {repair_error}", file=sys.stderr)
        return DeliveryResult(commit, paths, methods, failed_methods)


def matching_sources(value, state):
    return (isinstance(value, dict) and isinstance(value.get("sources"), dict)
            and all(state.get(name) == blob for name, blob in value["sources"].items()))


def cached_delivery(receipt, repo, head, state, prerequisites):
    value = read_json(receipt)
    if isinstance(value, str):
        return value if not prerequisites and repo.same_application(value, head) else None
    if (matching_sources(value, state) and value.get("prerequisites") == fingerprint(prerequisites)
            and isinstance(value.get("methods"), list)):
        return value
    return None


def cached_failures(cache, state):
    methods = set()
    for receipt in (cache / "receipts").glob("code-*.json"):
        try:
            value = read_json(receipt)
        except (SkillError, OSError):
            continue
        if (isinstance(value, dict) and isinstance(value.get("failed_methods"), list)
                and isinstance(value.get("methods"), list) and matching_sources(value, state)):
            methods.update(method for method in value["failed_methods"]
                           if isinstance(method, str) and method in value["methods"])
    return methods


def completed_methods(completed):
    return {method for value in completed.values() if isinstance(value, dict) for method in value["methods"]}


def save_completed(completed, head, state, failed_methods):
    for receipt, value in completed.items():
        if isinstance(value, str):
            updated = head
        else:
            updated = {**value, "head": head, "sources": {name: state.get(name) for name in value["sources"]}}
            if pending := failed_methods.intersection(value["methods"]):
                updated["failed_methods"] = sorted(pending)
            else:
                updated.pop("failed_methods", None)
        if read_json(receipt) != updated:
            atomic_write(receipt, json_bytes(updated))
        completed[receipt] = updated


def run_code(client, documents, source, args):
    _, focus = source
    records = read_knowledge(documents)
    all_features = features(records)
    if not all_features:
        if focus.strip():
            raise SkillError("В базе знаний нет функций со спецификациями для генерации кода.")
        print("В базе знаний пока нет функций для генерации кода.")
        return
    catalog = []
    specs = {}
    statuses = {}
    questions = {}
    for feature in all_features:
        item = load_spec(documents, feature)
        status = "missing"
        if item:
            context, pertinent = spec_context(records, feature, all_features)
            if item["knowledge_hash"] != knowledge_hash(context) or set(item["spec"]["dependencies"]) - set(all_features):
                status = "stale"
            else:
                checked = check_spec(item["spec"], pertinent, feature, all_features)
                questions[feature] = {f"{feature}/{key}": pertinent[key]["remaining"] for key in checked["blockers"]}
                questions[feature].update({f"{feature}/gap-{index}": gap
                                           for index, gap in enumerate(checked["gaps"], 1)})
                item = {**item, "blockers": checked["blockers"]}
                status = "draft" if questions[feature] else "ready"
            specs[feature] = item
        statuses[feature] = status
        catalog.append({"feature": feature, "status": status,
                        "summary": item["spec"]["summary"] if item else "",
                        "entrypoints": [contract["name"] for contract in item["spec"]["contracts"]] if item else []})

    available = {feature for feature, status in statuses.items() if status in ("ready", "draft")}
    selected = set(select_features(client, "generate_code", focus, catalog, available))
    if not selected:
        raise SkillError("Нет актуальной спецификации, готовой к генерации кода.")
    pending = list(selected & available)
    while pending:
        feature = pending.pop()
        for dependency in set(specs[feature]["spec"]["dependencies"]) - selected:
            selected.add(dependency)
            if dependency in available:
                pending.append(dependency)

    labels = {"missing": "сначала создайте спецификацию", "stale": "обновите спецификацию"}
    failures = {feature: labels[statuses[feature]] for feature in sorted(selected - available)}
    limit = None
    if not focus.strip() and available != set(all_features):
        print("Остальные спецификации\n" + "\n".join(f"{feature} — {labels[statuses[feature]]}"
                                                     for feature in sorted(set(all_features) - available)))
    if selected & available:
        preserve_schema = any(item["category"] == "global" and not item["delegated"] and SCHEMA_PROHIBITION.search(item["text"])
                              for item in records.values())
        repo = Repository(documents.root, preserve_schema=preserve_schema)
        repo.ensure_available()
        head = repo.head()
        state = repo.project_state(head)
        completed = {}
        known_failures = cached_failures(client.cache, state)
        generator = client.signature("generate_code", DELIVERY)
        dependencies = {feature: specs[feature]["spec"]["dependencies"] for feature in selected & available}
        workers = min(getattr(args, "jobs", 1), len(dependencies))
        with client.request_pool(workers) as pool:
            for ready in delivery_waves(selected & available, dependencies):
                jobs = {}
                for group in ready:
                    required = set().union(*(dependencies[feature] for feature in group)) - set(group)
                    if unavailable := required & failures.keys():
                        for feature in group:
                            failures[feature] = f"зависимости ещё не готовы ({', '.join(sorted(unavailable))})"
                        continue
                    prerequisites = [contract_reference(specs[name]) for name in sorted(required)]
                    delivery = [specs[feature] for feature in group]
                    open_questions = {key: text for feature in group for key, text in questions[feature].items()}
                    receipt = client.cache / "receipts" / f"code-{fingerprint([delivery, open_questions, generator])}.json"
                    cached = None if client.refresh else cached_delivery(receipt, repo, head, state, prerequisites)
                    if cached is not None:
                        completed[receipt] = cached
                        pending = known_failures.intersection(cached["methods"]) if isinstance(cached, dict) else set()
                        if pending:
                            print(f"{', '.join(group)}: черновик из кэша, красные тесты для ручной проверки.\n"
                                  + "\n".join(sorted(pending)))
                        else:
                            print(f"{', '.join(group)}: результат из кэша.")
                    else:
                        jobs[group] = (delivery, open_questions, prerequisites, receipt)

                if jobs and not shutil.which("dotnet"):
                    raise SkillError("Для проверки приёмочных тестов нужен dotnet из PATH.")
                prepared = {}
                if workers > 1 and len(jobs) > 1:
                    prepared = {group: pool.submit(prepare_delivery, client, repo, delivery, open_questions, head, prerequisites)
                                for group, (delivery, open_questions, prerequisites, _) in jobs.items()}
                for group, (delivery, open_questions, prerequisites, receipt) in jobs.items():
                    if open_questions:
                        print(f"{', '.join(group)}: генерация по спецификации с открытыми вопросами ({len(open_questions)}).")
                    try:
                        proposal = prepared[group].result() if group in prepared else None
                        result = deliver(client, documents, repo, delivery, open_questions, head, prerequisites=prerequisites,
                                         prepared=proposal, prior_methods=completed_methods(completed),
                                         known_failures=known_failures)
                    except (SkillError, OSError) as error:
                        if repo.head() != head:
                            raise SkillError("HEAD изменился во время генерации. Запустите скилл снова.") from error
                        reason = str(error)
                        if isinstance(error, CodexUsageLimit):
                            limit = reason
                            reason = "лимит Codex"
                        for feature in group:
                            failures[feature] = reason
                        continue
                    if result.head != head:
                        head = result.head
                        state = repo.project_state(head)
                    completed[receipt] = {"head": head, "prerequisites": fingerprint(prerequisites),
                                          "sources": {name: state.get(name) for name in sorted(result.paths)},
                                          "methods": sorted(result.methods)}
                    known_failures = result.failed_methods
                    save_completed(completed, head, state, known_failures)

        if any(isinstance(value, dict) and value.get("head") != head for value in completed.values()):
            if not shutil.which("dotnet"):
                raise SkillError("Для проверки приёмочных тестов нужен dotnet из PATH.")
            with tempfile.TemporaryDirectory(prefix="fitness-ai-tests-") as folder:
                checkout, _ = repo.snapshot(Path(folder), head)
                print("Проверка результатов из кэша на текущем HEAD.", file=sys.stderr)
                observed_failures = set()
                try:
                    verify(checkout, Path(folder) / "results", sorted(completed_methods(completed)))
                except VerificationError as error:
                    observed_failures = error.failed_methods
                    if not observed_failures or observed_failures - known_failures:
                        raise
                if repo.head() != head:
                    raise SkillError("HEAD изменился во время проверки. Запустите скилл снова.")
                documents.ensure_current()
                save_completed(completed, head, state, observed_failures)
        if repo.head() != head:
            raise SkillError("HEAD изменился во время генерации. Запустите скилл снова.")
    if failures:
        reasons = "\n".join(f"{feature}: {message}" for feature, message in failures.items())
        raise SkillError(f"{limit}\n{reasons}" if limit else reasons)
