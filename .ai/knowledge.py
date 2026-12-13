import ast
import re
from pathlib import Path

from skill_runtime import (BOOLEAN, INTEGER, SLUG, STRING, SkillError, array, atomic_write, choice,
                           compact, fingerprint, json_bytes, obj, read_json, validate)


CATEGORIES = ("business", "global", "implemented", "planned", "requirements", "open", "conventions")
SOURCE = obj(label=STRING, digest=STRING, first=INTEGER, last=INTEGER)
RECORD = obj(id=STRING, feature=STRING, category=choice(*CATEGORIES), text=STRING,
             sources=array(SOURCE), links=array(STRING), delegated=BOOLEAN, remaining=STRING,
             resolved_by=array(STRING))
SPAN = obj(first=INTEGER, last=INTEGER)
ASSERTION = {"feature": STRING, "text": STRING, "evidence": array(SPAN)}
NEW_RECORD = obj(**ASSERTION, category=choice(*CATEGORIES), delegated=BOOLEAN)
ADDITION = obj(**NEW_RECORD["properties"], links=array(STRING))
MERGE = obj(target=STRING, evidence=array(SPAN), links=array(STRING))
CONFLICT = obj(**ASSERTION, category=choice(*(category for category in CATEGORIES if category != "open")),
               target=STRING, question=STRING, links=array(STRING))
RESOLUTION = obj(target=STRING, via=array(obj(group=choice("additions", "merges"), index=INTEGER)), remaining=STRING)
INITIAL_INGEST = obj(additions=array(NEW_RECORD))
INGEST = obj(additions=array(ADDITION), merges=array(MERGE), conflicts=array(CONFLICT), resolutions=array(RESOLUTION))
INGEST_SCHEMAS = (INITIAL_INGEST, INGEST)
FINDING = obj(feature=STRING, kind=choice("entailed", "question"), text=STRING, premises=array(STRING))
REVEAL = obj(findings=array(FINDING))
ANSWER = obj(answer=STRING, status=choice("answered", "partial", "insufficient"), knowledge=array(STRING))
CODE_EXTENSIONS = {".cs", ".py", ".sql", ".js", ".jsx", ".ts", ".tsx", ".java", ".go", ".rs", ".cpp",
                   ".kt", ".fs", ".rb", ".php", ".swift", ".c", ".h", ".sh"}
INLINE_CODE = re.compile(r"(?m)^\s*(?:(?:public |internal |private |static )*class \w+\s*[:{(]|"
                         r"(?:async )?def \w+\(|using [\w.]+;|namespace [\w.]+[;{]|"
                         r"(?:export )?(?:async )?function \w+\(|#include\s*[<\"]|CREATE TABLE\s+\w+\s*\()")
CS_SYMBOL = re.compile(r"^\s*(?:\[\w|namespace\s|(?:public|private|internal|protected)\s)")


def feature_name(value):
    if len(value) > 64 or not SLUG.fullmatch(value):
        raise SkillError(f"Недопустимый идентификатор функциональности {value!r}")
    return value


def sorted_unique(items):
    return sorted(set(items))


def references(items, known):
    if missing := set(items) - known.keys():
        raise SkillError(f"Неизвестные ссылки на знания: {', '.join(sorted(missing))}")
    return sorted_unique(items)


def read_knowledge(documents):
    records = {}
    for category in CATEGORIES:
        name = f"docs/{category}/index.json"
        items = documents.load(name)
        if items is None:
            continue
        validate(items, array(RECORD), name)
        for item in items:
            feature_name(item["feature"])
            identifier = item["id"]
            if not identifier or not item["text"].strip() or item["category"] != category or identifier in records:
                raise SkillError(f"Некорректная или повторная запись {identifier!r} в {name}")
            if category != "open" and (item["remaining"] or item["resolved_by"] or item["delegated"]):
                raise SkillError(f"Поля открытого вопроса заданы в записи {identifier}")
            records[identifier] = item
    for item in records.values():
        references(item["links"] + item["resolved_by"], records)
    return records


def public_knowledge(records):
    return [{name: value for name, value in item.items() if name != "sources" and
             (value or name in ("id", "feature", "category", "text") or
              item["category"] == "open" and name in ("remaining", "delegated"))}
            for _, item in sorted(records.items())]


def features(records):
    return sorted({item["feature"] for item in records.values() if item["feature"] != "global"
                   and item["category"] not in ("global", "conventions", "open")})


def ingest_schema(existing):
    if not existing:
        return INITIAL_INGEST
    properties = INGEST["properties"].copy()
    targets = sorted(key for key, item in existing.items() if item["category"] != "open")
    if targets:
        properties["conflicts"] = array(obj(**{**CONFLICT["properties"], "target": choice(*targets)}))
    else:
        del properties["conflicts"]
    return obj(**properties)


def apply_ingest(result, existing, label, digest, start, end, kind, findings=None):
    updated = existing.copy()
    accepted = {}
    for group in ("additions", "merges", "conflicts"):
        for index, change in enumerate(result.get(group, [])):
            links = references(change.get("links", []), existing)
            if group == "merges":
                identifier = change["target"]
                references([identifier], existing)
                old = updated[identifier]
            else:
                feature = feature_name(change["feature"])
                category = change["category"]
                text = change["text"].strip()
                if not text:
                    raise SkillError(f"Пустое утверждение для {feature}.")
                remaining = text if category == "open" else ""
                if group == "conflicts":
                    target = change["target"]
                    references([target], existing)
                    if existing[target]["category"] == "open":
                        raise SkillError(f"Для противоречия нужна подтверждённая запись. {target} — открытый вопрос.")
                    remaining = change["question"].strip() or f"Как согласовать новое требование с записью {target}?"
                    links.append(target)
                    text = f"{remaining}\nВходное утверждение ({category}): {text}"
                    category = "open"
                identifier = f"k-{fingerprint([category, feature, text])[:20]}"
                old = updated.get(identifier) or {
                    "id": identifier, "feature": feature, "category": category, "text": text,
                    "sources": [], "links": [], "resolved_by": [], "remaining": remaining,
                    "delegated": category == "open" and group == "additions" and change["delegated"],
                }

            spans = {(span["first"], span["last"]) for span in change["evidence"]}
            if not spans or any(not start <= first <= last <= end for first, last in spans):
                raise SkillError(f"Неверный диапазон источника для {old['feature']}.")
            sources = [{"label": label, "digest": digest, "first": first, "last": last} for first, last in sorted(spans)]
            category = old["category"]
            if kind == "code" and category not in ("implemented", "conventions", "open"):
                raise SkillError("Статический анализ может подтвердить лишь наблюдаемое поведение, соглашения и вопросы.")
            if kind == "composite":
                covered = [findings[line - 1] for first, last in sorted(spans) for line in range(first, last + 1)]
                if category != "open" and any(item["kind"] == "question" for item in covered):
                    raise SkillError("Открытый вопрос использован как подтверждённое знание.")
                links += [item for finding in covered for item in finding["premises"]]

            combined_sources = {compact(source): source for source in old["sources"] + sources}
            updated[identifier] = {**old, "sources": [combined_sources[key] for key in sorted(combined_sources)],
                                   "links": sorted(set(old["links"] + links) - {identifier})}
            if category != "open":
                accepted[group, index] = identifier

    resolved = set()
    for resolution in result.get("resolutions", []):
        target = resolution["target"]
        via = [(item["group"], item["index"]) for item in resolution["via"]]
        old = existing.get(target)
        if (not old or old["category"] != "open" or not old["remaining"] or target in resolved
                or not via or any(index not in accepted for index in via)):
            raise SkillError(f"Нет подтверждённых изменений для проработки вопроса {target}")
        resolved.add(target)
        updated[target] = {**updated[target], "remaining": resolution["remaining"].strip(),
                           "resolved_by": sorted_unique(old["resolved_by"] + [accepted[index] for index in via])}
    return updated


def source_kind(label, text, override):
    if override != "auto":
        return override
    if Path(label).suffix.lower() in CODE_EXTENSIONS or (label in ("inline", "stdin") and INLINE_CODE.search(text)):
        return "code"
    return "text"


def static_outline(label, text, lines):
    if label.endswith(".py") or re.search(r"(?m)^(?:async )?def \w+\(", text):
        try:
            tree = ast.parse(text)
        except SyntaxError:
            return {}
        return {node.lineno: node.name for node in ast.walk(tree)
                if isinstance(node, (ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef))}
    return {line: value.strip()[:160] for line, value in enumerate(lines, 1) if CS_SYMBOL.match(value)}


def chunks(lines, budget):
    first = 0
    while first < len(lines):
        last = first
        used = 0
        boundary = first
        while last < len(lines):
            line_bytes = len(lines[last].encode()) + 12
            if last > first and used + line_bytes > budget:
                break
            if lines[last].startswith("#") and used >= budget * 0.55:
                boundary = last
            used += line_bytes
            last += 1
        if last < len(lines) and boundary > first:
            last = boundary
        yield first + 1, last
        first = last


def ingest(client, existing, label, text, kind, findings=None):
    lines = text.splitlines()
    if not any(line.strip() for line in lines):
        return existing
    digest = fingerprint(text)
    outline = static_outline(label, text, lines) if kind == "code" else {}
    updated = existing
    budget = min(14000, max(1000, client.max_context // 3), max(1400, client.max_output * 2))
    for first, last in chunks(lines, budget):
        context = {"kind": kind, "label": label,
                   "lines": [f"{number}: {lines[number - 1]}" for number in range(first, last + 1)],
                   "outline": {number: outline[number] for number in sorted(outline) if first <= number <= last},
                   "knowledge": public_knowledge(updated)}
        def check(result):
            return apply_ingest(result, updated, label, digest, first, last, kind, findings)

        try:
            updated = client.ask("process_requirements", ingest_schema(updated), context, check)
        except SkillError as error:
            raise SkillError(f"{label}, строки {first}–{last}. {error}") from error
    return updated


def write_knowledge(documents, before, after):
    updates = {}
    for category in CATEGORIES:
        items = [item for _, item in sorted(after.items()) if item["category"] == category]
        if any(before.get(item["id"]) != item for item in items):
            updates[f"docs/{category}/index.json"] = items
    documents.publish(updates)


def run_process(client, documents, source, args):
    label, text = source
    if not text.strip():
        print("Вход пуст. Знаний для записи нет.")
        return
    kind = source_kind(label, text, args.kind)
    before = read_knowledge(documents)
    key = fingerprint([label, text, kind, client.signature("process_requirements", INGEST_SCHEMAS)])
    receipt = client.cache / "receipts" / f"process-{key}.json"
    if not client.refresh and read_json(receipt) == fingerprint(before):
        print("Этот источник уже обработан для текущей базы знаний.")
        return
    after = ingest(client, before, label, text, kind)
    write_knowledge(documents, before, after)
    atomic_write(receipt, json_bytes(fingerprint(after)))
    print(f"Новых записей {len(after.keys() - before.keys())}, обновлённых {sum(after[key] != before[key] for key in before)}.")


def check_findings(result, known):
    findings = {}
    for item in result["findings"]:
        feature_name(item["feature"])
        parents = references(item["premises"], known)
        text = item["text"].strip()
        if len(parents) < 2 or not text or any(known[parent]["category"] == "open" for parent in parents):
            raise SkillError("Для пересечения нужны два подтверждённых знания и сформулированный вывод.")
        finding = {**item, "text": text, "premises": parents}
        findings[compact(finding)] = finding
    return [findings[key] for key in sorted(findings)]


def run_reveal(client, documents, source, args):
    _, focus = source
    before = read_knowledge(documents)
    if sum(item["category"] != "open" for item in before.values()) < 2:
        print("Для поиска пересечений нужны хотя бы два подтверждённых знания.")
        return
    key = fingerprint([focus.strip(), client.signature("reveal_composite_knowledges", REVEAL),
                       client.signature("process_requirements", INGEST_SCHEMAS)])
    receipt = client.cache / "receipts" / f"reveal-{key}.json"
    if not client.refresh and read_json(receipt) == fingerprint(before):
        print("Пересечения в текущей базе знаний уже проанализированы.")
        return
    findings = client.ask("reveal_composite_knowledges", REVEAL,
                          {"focus": focus.strip(), "knowledge": public_knowledge(before)},
                          lambda result: check_findings(result, before))
    after = before
    if findings:
        text = "\n".join(compact(item) for item in findings)
        label = f"composite:{fingerprint(text)[:20]}"
        after = ingest(client, before, label, text, "composite", findings)
        write_knowledge(documents, before, after)
    atomic_write(receipt, json_bytes(fingerprint(after)))
    print(f"Найдено пересечений {len(findings)}, новых записей {len(after.keys() - before.keys())}.")


def run_ask(client, documents, source, args):
    question = source[1].strip()
    if not question:
        raise SkillError("Укажите вопрос к базе знаний.")
    records = read_knowledge(documents)
    if not records:
        print("База знаний пуста. Пока на этот вопрос ответить нельзя.")
        return

    def check(result):
        answer = result["answer"].strip()
        used = references(result["knowledge"], records)
        if not answer or (result["status"] != "insufficient" and not used):
            raise SkillError("Ответ должен содержать текст и ссылки на знания, которыми он подтверждён.")
        return answer, used

    answer, used = client.ask("ask_knowledgebase", ANSWER, {"question": question, "knowledge": public_knowledge(records)}, check)
    print(answer)
    if used:
        print("\nИсточники в базе")
        for category in sorted({records[key]["category"] for key in used}):
            print(f"- docs/{category}/index.json")
