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
from pathlib import Path, PurePosixPath

from knowledge import features, read_knowledge
from skill_runtime import SLUG, STRING, SkillError, array, atomic_write, choice, compact, fingerprint, json_bytes, obj, path_in, read_json
from specifications import check_spec, knowledge_hash, load_spec, select_features, spec_context


PROJECTS = {"Common", "DataAccessLayer", "WebApi", "WebApi.Tests"}
TEST_PROJECT = "WebApi.Tests"
SOLUTION = "FitnessClub.sln"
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


class VerificationError(SkillError):
    def __init__(self, message, diagnostic=""):
        super().__init__(message)
        self.diagnostic = diagnostic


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
    def __init__(self, directory):
        self.directory = directory
        self.env = subprocess_env()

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
    return (len(path.parts) > 1 and path.parts[0] in PROJECTS and path.suffix in (".cs", ".csproj")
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


def check_delivery(result, checkout, files, context, expected, open_questions):
    status = result["status"]
    if not result["summary"].strip():
        raise SkillError("Генератор не сформулировал результат.")
    if status in ("need_context", "blocked"):
        if result["edits"] or result["coverage"] or result["assumptions"]:
            raise SkillError("Незавершённый результат содержит изменения, покрытие или допущения.")
        if status == "need_context" and (not result["read"] or set(result["read"]) - (set(files) - context.keys())):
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
    if expected - covered or draft_features - covered_features or (status == "implement" and not changed_tests):
        raise SkillError("Нужно покрыть каждый заданный сценарий и проверить подтверждённое поведение каждой черновой спецификации.")
    return result, patch


def verify(checkout, results, methods):
    env = {**subprocess_env(), "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false"}
    result = command(["dotnet", "test", SOLUTION, "--nologo", "--logger", "trx", "--results-directory", str(results)],
                     checkout, env=env, timeout=360)
    log = (result.stdout + result.stderr).decode(errors="replace")
    if result.returncode:
        diagnostics = re.findall(r"(?m)^.*\berror CS\d+:.*$", log)
        if not diagnostics and not re.search(r"AssemblyInitialize|RedisConnectionException|NpgsqlException", log):
            diagnostics = re.findall(r"(?m)^\s*Failed [\w.]+\b.*$", log)
        raise VerificationError(f"dotnet test завершился с кодом {result.returncode}:\n{log[-4500:].strip()}",
                                "\n".join(sorted(set(diagnostics)))[:3500])
    passed = set()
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
            if item.get("outcome") == "Passed" and item.get("testId") in tests:
                passed.add(tests[item.get("testId")])
    if missing := set(methods) - passed:
        raise VerificationError("В результатах dotnet test не найдены успешные приёмочные тесты: " + ", ".join(sorted(missing)),
                                "Проверьте тестовые атрибуты и полные имена методов: " + ", ".join(sorted(missing)))


def delivery_groups(selected, dependencies):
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
    remaining = set(selected)
    while groups:
        ready = [group for group in groups
                 if not ((set().union(*(closure[feature] for feature in group)) - set(group)) & remaining)]
        for group in sorted(ready):
            yield group
            groups.remove(group)
            remaining.difference_update(group)


def deliver(client, documents, repo, specs, open_questions, head):
    group = [item["feature"] for item in specs]
    expected = {f"{item['feature']}/{case['id']}" for item in specs for case in item["spec"]["scenarios"]}
    if open_questions:
        assumptions = array(obj(**{**ASSUMPTION["properties"], "issue": choice(*sorted(open_questions))}))
    else:
        assumptions = {**DELIVERY["properties"]["assumptions"], "maxItems": 0}
    schema = obj(**{**DELIVERY["properties"], "assumptions": assumptions})
    schema["description"] = ("Полные исходники для правок находятся в files. reference_excerpts содержат выдержки для справки. "
                             "Запрашивай полный файл из выдержек, только если нужных сведений в ней нет. "
                             "Уже переданные файлы остаются в контексте при догрузке.")
    with tempfile.TemporaryDirectory(prefix="fitness-ai-") as folder:
        temporary = Path(folder)
        checkout, files = repo.snapshot(temporary, head)
        projected_specs = implementation_specs(specs)
        initial = initial_context(checkout, files, projected_specs, client.max_context)
        budget = min(20500, client.max_context // 4)
        request = {"phase": "implement", "specifications": projected_specs, "open_questions": open_questions,
                   "available_paths": files}
        excerpts = seed_references(checkout, files, initial)

        def ask(source_files, extra, stage):
            payload = {**request, **extra, "files": source_files}
            reference_only = {name: lines for name, lines in excerpts.items() if name not in source_files}
            if reference_only:
                payload["reference_excerpts"] = reference_only
            print(f"{', '.join(group)}: {stage}, исходников {len(source_files)} из {len(files)}, "
                  f"контекст {len(compact(payload).encode())} байт.", file=sys.stderr)
            return client.ask("generate_code", schema, payload,
                              lambda result: check_delivery(result, checkout, files, source_files, expected, open_questions))

        context = initial
        plan, patch = ask(context, {}, "генерация")
        for follow_up in range(2):
            if plan["status"] != "need_context":
                break
            requested = {name: text_of(path_in(checkout, name).read_bytes()) for name in sorted(set(plan["read"]))}
            context = {**context, **requested}
            plan, patch = ask(context, {"context_complete": follow_up == 1}, "уточнение исходников")
        for attempt in range(2):
            if plan["status"] in ("blocked", "need_context"):
                raise SkillError(plan["summary"])
            if patch:
                repo.check_target(head, sorted(patch))
            for name, (_, data) in patch.items():
                path = path_in(checkout, name)
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(data)
            methods = [item["method"] for item in plan["coverage"]]
            print(f"{', '.join(group)}: запуск приёмочных тестов через dotnet test.", file=sys.stderr)
            try:
                verify(checkout, temporary / f"results-{attempt}", methods)
                break
            except VerificationError as error:
                if attempt or not error.diagnostic:
                    raise
                for name, (before, _) in patch.items():
                    path = path_in(checkout, name)
                    if before is None:
                        path.unlink()
                    else:
                        path.write_bytes(before)
                diagnostic = error.diagnostic.replace(str(checkout), "").strip()
                repair_names = {name for name, (before, _) in patch.items() if before is not None}
                diagnostic_paths = diagnostic.replace("\\", "/")
                repair_names.update(name for name in files if name in diagnostic_paths)
                needed = {name: text_of(path_in(checkout, name).read_bytes()) for name in sorted(repair_names)}
                previous = {key: plan[key] for key in ("edits", "coverage", "assumptions")}
                extra = {"context_complete": True, "previous": previous, "diagnostic": diagnostic}
                repair_budget = max(budget // 3, budget - len(compact(extra).encode()))
                context = fit_sources(initial, repair_budget, needed)
                plan, patch = ask(context, extra, "исправление")

        notes = [f"{item['issue']} — {item['choice']} ({item['rationale']})" for item in plan["assumptions"]]
        if not patch:
            if repo.head() != head:
                raise SkillError("HEAD изменился во время проверки. Запустите скилл снова.")
            documents.ensure_current()
            print(f"{', '.join(group)}: код и приёмочные сценарии уже есть, тесты прошли.")
            if notes:
                print("Допущения по открытым вопросам\n" + "\n".join(notes))
            return head
        summary = " ".join(plan["summary"].split())[:150]
        decisions = [f"{item['feature']}/{decision['open_id']} — {decision['choice']} ({decision['rationale']})"
                     for item in specs for decision in item["spec"]["decisions"]]
        paragraphs = ["Приёмочные сценарии: " + ", ".join(sorted(expected))]
        if decisions:
            paragraphs.append("Принятые решения\n" + "\n".join(decisions))
        if notes:
            paragraphs.append("Допущения по открытым вопросам\n" + "\n".join(notes))
        paragraphs.append("\n".join(f"AI-Spec: {item['feature']} {fingerprint(item['spec'])}" for item in specs))
        body = "\n\n".join(paragraphs)
        commit = repo.commit(head, patch, f"feat({group[0]}): {summary}", body, documents)
        print(f"{commit[:12]} {', '.join(group)}: {summary}")
        return commit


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
    labels = {"missing": "сначала создайте спецификацию", "stale": "обновите спецификацию"}
    failures = {feature: labels[statuses[feature]] for feature in sorted(selected - available)}
    if not focus.strip() and available != set(all_features):
        print("Остальные спецификации\n" + "\n".join(f"{feature} — {labels[statuses[feature]]}"
                                                     for feature in sorted(set(all_features) - available)))
    if selected & available:
        repo = Repository(documents.root)
        repo.ensure_available()
        head = repo.head()
        successes = []
        generator = client.signature("generate_code", DELIVERY)
        dependencies = {feature: specs[feature]["spec"]["dependencies"] for feature in selected & available}
        for group in delivery_groups(selected & available, dependencies):
            if unavailable := (set().union(*(dependencies[feature] for feature in group)) & failures.keys()):
                for feature in group:
                    failures[feature] = f"зависимости ещё не готовы ({', '.join(sorted(unavailable))})"
                continue
            delivery = [specs[feature] for feature in group]
            open_questions = {key: text for feature in group for key, text in questions[feature].items()}
            receipt = client.cache / "receipts" / f"code-{fingerprint([delivery, open_questions, generator])}.json"
            if not client.refresh and read_json(receipt) == head:
                print(f"{', '.join(group)}: результат для текущего HEAD уже проверен.")
                successes.append(receipt)
                continue
            if not shutil.which("dotnet"):
                raise SkillError("Для проверки приёмочных тестов нужен dotnet из PATH.")
            if open_questions:
                print(f"{', '.join(group)}: генерация по спецификации с открытыми вопросами ({len(open_questions)}).")
            try:
                head = deliver(client, documents, repo, delivery, open_questions, head)
            except (SkillError, OSError) as error:
                for feature in group:
                    failures[feature] = str(error)
                head = repo.head()
                continue
            successes.append(receipt)
            for completed in successes:
                atomic_write(completed, json_bytes(head))
    if failures:
        raise SkillError("\n".join(f"{feature}: {message}" for feature, message in failures.items()))
