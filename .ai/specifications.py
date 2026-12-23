import re
import sys
from concurrent.futures import as_completed
from textwrap import indent

from knowledge import feature_name, features, public_knowledge, read_knowledge, references, sorted_unique
from skill_runtime import INTEGER, STRING, SkillError, array, choice, fingerprint, obj, validate


SELECTION = obj(features=array(STRING), reason=STRING)
ENTRYPOINT = re.compile(r"^`?((?:GET|POST|PUT|PATCH|DELETE|HEAD|OPTIONS) /[\w/{}-]+)")
RULE = obj(behavior=STRING, knowledge=array(STRING))
CONTRACT = obj(name=STRING, inputs=array(STRING), outcomes=array(STRING), knowledge=array(STRING))
SCENARIO = obj(id=STRING, given=array(STRING), when=STRING, then=array(STRING), knowledge=array(STRING))
DECISION = obj(open_id=STRING, choice=STRING, rationale=STRING)
SPEC = obj(title=STRING, summary=STRING, dependencies=array(STRING), contracts=array(CONTRACT),
           rules=array(RULE), scenarios=array(SCENARIO), decisions=array(DECISION), gaps=array(STRING))
STORED = obj(version=INTEGER, feature=STRING, knowledge_hash=STRING, generator=STRING, blockers=array(STRING), spec=SPEC)


def spec_context(records, feature, all_features):
    scope = {key for key, item in records.items() if item["feature"] in (feature, "global")}
    feature_ids = {key for key, item in records.items() if item["feature"] == feature}
    scope.update(key for key, item in records.items() if feature_ids.intersection(item["links"]))
    pertinent = {key: records[key] for key in scope if records[key]["category"] != "open" or records[key]["remaining"]}
    for item in tuple(pertinent.values()):
        for key in item["links"]:
            if records[key]["category"] != "open":
                pertinent[key] = records[key]
    return {"feature": feature, "feature_ids": list(all_features), "knowledge": public_knowledge(pertinent)}, pertinent


def knowledge_hash(context):
    return fingerprint([context["feature"], context["knowledge"]])


def spec_schema(pertinent, feature, all_features):
    confirmed = sorted(key for key, item in pertinent.items() if item["category"] != "open")
    delegated = sorted(key for key, item in pertinent.items()
                       if item["category"] == "open" and item["delegated"] and item["remaining"])
    dependencies = sorted(set(all_features) - {feature})
    fields = SPEC["properties"].copy()
    definitions = {}
    if confirmed:
        definitions["knowledge_id"] = choice(*confirmed)
        evidence = {**array({"$ref": "#/$defs/knowledge_id"}), "minItems": 1}
        for name, row in (("contracts", CONTRACT), ("rules", RULE), ("scenarios", SCENARIO)):
            fields[name] = array(obj(**{**row["properties"], "knowledge": evidence}))
    else:
        for name in ("contracts", "rules", "scenarios"):
            fields[name] = {**fields[name], "maxItems": 0}
    fields["dependencies"] = array(choice(*dependencies)) if dependencies else {**fields["dependencies"], "maxItems": 0}
    fields["decisions"] = (array(obj(**{**DECISION["properties"], "open_id": choice(*delegated)})) if delegated
                          else {**fields["decisions"], "maxItems": 0})
    schema = obj(**fields)
    if definitions:
        schema["$defs"] = definitions
    return schema


def select_features(client, skill, focus, catalog, default=None):
    known = {item["feature"] for item in catalog}
    if not focus.strip():
        return sorted(known if default is None else default)
    direct = set(re.split(r"[\s,]+", focus.strip()))
    if direct <= known:
        return sorted(direct)
    if not known:
        raise SkillError("В каталоге нет функциональности для выбора.")

    def check(result):
        selected = sorted_unique(result["features"])
        if not set(selected) <= known:
            raise SkillError("Выбор ссылается на неизвестную функциональность.")
        return selected, result["reason"].strip()

    schema = obj(features=array(choice(*sorted(known))), reason=STRING)
    selected, reason = client.ask(skill, schema, {"phase": "select", "request": focus.strip(), "catalog": catalog},
                                  check, max_output=1500, effort="low", cached_schema=SELECTION)
    if not selected:
        raise SkillError(reason or "Подходящая функциональность не найдена.")
    return selected


def check_spec(spec, pertinent, feature, all_features):
    if not spec["title"].strip() or not spec["summary"].strip() or any(not gap.strip() for gap in spec["gaps"]):
        raise SkillError(f"В спецификации {feature} нужен заголовок, назначение и конкретные пробелы.")
    dependencies = sorted_unique(spec["dependencies"])
    if feature in dependencies or set(dependencies) - set(all_features):
        raise SkillError(f"В спецификации {feature} указаны недопустимые зависимости.")
    cases = set()
    coverage = set()
    normative = {key: item for key, item in pertinent.items() if item["category"] != "open"}
    delegated = {key: item for key, item in pertinent.items() if item["category"] == "open" and item["delegated"]}
    for section, text_fields, list_fields in (("contracts", ("name",), ("inputs", "outcomes")),
                                              ("rules", ("behavior",), ()),
                                              ("scenarios", ("when",), ("given", "then"))):
        for item in spec[section]:
            item["knowledge"] = references(item["knowledge"], normative)
            if (not item["knowledge"] or any(not item[key].strip() for key in text_fields)
                    or any(any(not line.strip() for line in item[key]) for key in list_fields)):
                raise SkillError(f"Неполная запись {section} в спецификации {feature}")
            if section == "contracts" and not item["outcomes"]:
                raise SkillError(f"В контракте {feature} отсутствует наблюдаемый результат.")
            if section == "scenarios":
                case = feature_name(item["id"])
                if case in cases or not item["then"]:
                    raise SkillError(f"Приёмочный сценарий {feature}/{case} повторяется или не задаёт результат.")
                cases.add(case)
                coverage.update(item["knowledge"])
    decided = set()
    for decision in spec["decisions"]:
        key = decision["open_id"]
        if (key not in delegated or key in decided or not decision["choice"].strip()
                or not decision["rationale"].strip()):
            raise SkillError(f"Недопустимое решение по открытому вопросу {key} в спецификации {feature}")
        decided.add(key)
    blockers = {key for key, item in pertinent.items() if item["category"] == "open" and not item["delegated"]}
    if not blockers and not spec["gaps"]:
        required = {key for key, item in normative.items() if item["feature"] == feature
                    and item["category"] in ("requirements", "business")}
        own_choices = {key for key, item in delegated.items() if item["feature"] == feature}
        if required - coverage or own_choices - decided or not cases or not spec["contracts"]:
            missing = ", ".join(sorted((required - coverage) | (own_choices - decided)))
            raise SkillError(f"Спецификация {feature} не определяет все контракты, решения и сценарии. {missing}".rstrip())
    return {**spec, "dependencies": dependencies, "blockers": sorted(blockers),
            "contracts": sorted(spec["contracts"], key=lambda item: item["name"]),
            "rules": sorted(spec["rules"], key=lambda item: item["behavior"]),
            "scenarios": sorted(spec["scenarios"], key=lambda item: item["id"]),
            "decisions": sorted(spec["decisions"], key=lambda item: item["open_id"]),
            "gaps": sorted_unique(spec["gaps"])}


def load_spec(documents, feature):
    value = documents.load(f"docs/specifications/{feature}.json")
    if value is not None:
        validate(value, STORED, f"спецификация {feature}")
        if value["version"] != 1 or value["feature"] != feature:
            raise SkillError(f"Неверная версия или идентификатор в спецификации {feature}")
    return value


def spec_readme(feature, spec):
    identifier = fingerprint(spec)
    title = " ".join(spec["title"].strip().splitlines())
    paragraphs = [f"# {title}", spec["summary"].strip(), f"AI-Spec: `{feature}` `{identifier}`"]

    def bullets(heading, items):
        rows = []
        for item in items:
            first, separator, rest = item.strip().partition("\n")
            rows.append(f"- {first}{separator}{indent(rest, '  ')}")
        if rows:
            paragraphs.extend([heading, "\n".join(rows)])

    def sources(item):
        return "**Записи базы знаний** " + ", ".join(f"`{key}`" for key in item["knowledge"])

    bullets("## Зависимости", (f"`{name}`" for name in spec["dependencies"]))
    if spec["contracts"]:
        paragraphs.append("## Контракты")
        for contract in spec["contracts"]:
            name = " ".join(contract["name"].strip().splitlines())
            paragraphs.append(f"### {name}")
            bullets("**Входные данные**", contract["inputs"])
            bullets("**Результаты**", contract["outcomes"])
            paragraphs.append(sources(contract))
    bullets("## Правила", (f"{rule['behavior']}\n\n{sources(rule)}" for rule in spec["rules"]))
    if spec["scenarios"]:
        paragraphs.append("## Приёмочные сценарии")
        for scenario in spec["scenarios"]:
            paragraphs.append(f"### `{feature}/{scenario['id']}`")
            bullets("**Предусловия**", scenario["given"])
            paragraphs.append(f"**Действие**\n\n{scenario['when'].strip()}")
            bullets("**Ожидаемый результат**", scenario["then"])
            paragraphs.append(sources(scenario))
    bullets("## Принятые решения", (f"`{item['open_id']}` — {item['choice']}\n\n{item['rationale']}"
                                   for item in spec["decisions"]))
    bullets("## Пробелы в спецификации", spec["gaps"])
    return identifier, f"wiki/{feature}/{identifier}/README.md", ("\n\n".join(paragraphs) + "\n").encode()


def generate_specification(client, feature, context, pertinent, signature, index, total):
    print(f"Спецификация {index}/{total} {feature}, записей знаний {len(pertinent)}.", file=sys.stderr)
    all_features = context["feature_ids"]
    try:
        result = client.ask("generate_specifications", spec_schema(pertinent, feature, all_features),
                            {"phase": "specify", **context},
                            lambda result: check_spec(result, pertinent, feature, all_features), cached_schema=SPEC)
    except (SkillError, OSError) as error:
        raise SkillError(f"Спецификация {feature}. {error}") from error
    blockers = result.pop("blockers")
    return {"version": 1, "feature": feature, "knowledge_hash": knowledge_hash(context), "generator": signature,
            "blockers": blockers, "spec": result}


def report_specification(value, state):
    blocked = len(value["blockers"]) + len(value["spec"]["gaps"])
    note = f", открытых блокеров {blocked}" if blocked else ""
    print(f"Спецификация {value['feature']} {state}{note}.", flush=True)


def run_specifications(client, documents, source, args):
    _, focus = source
    records = read_knowledge(documents)
    all_features = features(records)
    if not all_features:
        print("В базе знаний пока нет функциональности для спецификации.")
        return
    catalog = []
    rank = {category: index for index, category in enumerate(("planned", "requirements", "business", "implemented"))}
    for feature in all_features:
        descriptions = sorted((item for item in records.values() if item["feature"] == feature and item["category"] in rank),
                              key=lambda item: (rank[item["category"]], item["id"]))
        entrypoints = {match.group(1) for item in descriptions if (match := ENTRYPOINT.match(item["text"].lstrip()))}
        examples = [item["text"] if len(item["text"]) <= 240 else item["text"][:240].rsplit(" ", 1)[0] + "…"
                    for item in descriptions[:3]]
        catalog.append({"feature": feature, "entrypoints": sorted(entrypoints), "examples": examples})
    selected = select_features(client, "select_specifications", focus, catalog)
    signature = client.signature("generate_specifications", SPEC)
    jobs = {}
    for index, feature in enumerate(selected, 1):
        context, pertinent = spec_context(records, feature, all_features)
        old = load_spec(documents, feature)
        if (not client.refresh and old and old["knowledge_hash"] == knowledge_hash(context) and old["generator"] == signature
                and set(old["spec"]["dependencies"]) <= set(all_features)):
            report_specification(old, "актуальна")
        else:
            jobs[feature] = (feature, context, pertinent, signature, index, len(selected))

    def publish(value):
        documents.publish({f"docs/specifications/{value['feature']}.json": value})
        report_specification(value, "записана")

    workers = min(len(jobs), getattr(args, "jobs", 1))
    if workers < 2:
        for task in jobs.values():
            publish(generate_specification(client, *task))
    else:
        failures = {}
        with client.request_pool(workers) as pool:
            pending = {pool.submit(generate_specification, client, *task): feature for feature, task in jobs.items()}
            for future in as_completed(pending):
                try:
                    value = future.result()
                except SkillError as error:
                    failures[pending[future]] = str(error)
                else:
                    publish(value)
        if failures:
            raise SkillError("\n".join(failures[feature] for feature in sorted(failures)))
    documents.ensure_current()
