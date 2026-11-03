"""Validate this handoff package without third-party dependencies.

The schema-example checker implements only the JSON Schema keywords used by the
bundled contracts. It is NOT a general JSON Schema engine or a production
validator. Application implementation must use a maintained full validator and
the additional business checks listed in CONTRACT-NOTES.txt.
"""
from pathlib import Path
from datetime import datetime
from uuid import UUID
import argparse
import hashlib
import json
import re
import sys

sys.stdout.reconfigure(encoding="utf-8")
ROOT = Path(__file__).resolve().parents[1]


def load(name):
    return json.loads((ROOT / name).read_text(encoding="utf-8"))


def errors(value, schema, path="$"):
    found = []
    types = schema.get("type")
    if types:
        matches = {
            "object": isinstance(value, dict), "array": isinstance(value, list),
            "string": isinstance(value, str), "integer": type(value) is int,
            "number": type(value) in (int, float), "boolean": type(value) is bool,
            "null": value is None,
        }
        if not any(matches[t] for t in ([types] if isinstance(types, str) else types)):
            return [path + ": wrong type"]
    if "const" in schema and value != schema["const"]:
        found.append(path + ": wrong constant")
    if "enum" in schema and value not in schema["enum"]:
        found.append(path + ": outside enum")
    if "anyOf" in schema and not any(not errors(value, option, path) for option in schema["anyOf"]):
        found.append(path + ": no anyOf branch matched")
    for option in schema.get("allOf", []):
        found.extend(errors(value, option, path))
    if "if" in schema and not errors(value, schema["if"], path):
        found.extend(errors(value, schema.get("then", {}), path))
    if isinstance(value, dict):
        properties = schema.get("properties", {})
        for key in schema.get("required", []):
            if key not in value:
                found.append(path + ": missing " + key)
        if schema.get("additionalProperties") is False:
            found.extend(path + ": unexpected " + key for key in value.keys() - properties.keys())
        for key in value.keys() & properties.keys():
            found.extend(errors(value[key], properties[key], path + "." + key))
    if isinstance(value, list):
        if len(value) < schema.get("minItems", 0) or len(value) > schema.get("maxItems", float("inf")):
            found.append(path + ": array length")
        if schema.get("uniqueItems") and len({json.dumps(v, sort_keys=True) for v in value}) != len(value):
            found.append(path + ": duplicate item")
        for index, item in enumerate(value):
            found.extend(errors(item, schema.get("items", {}), path + f"[{index}]"))
    if isinstance(value, str):
        if len(value) < schema.get("minLength", 0) or len(value) > schema.get("maxLength", float("inf")):
            found.append(path + ": string length")
        if "pattern" in schema and not re.search(schema["pattern"], value):
            found.append(path + ": pattern")
        try:
            if schema.get("format") == "uuid":
                if str(UUID(value)).lower() != value.lower():
                    raise ValueError("non-canonical uuid")
            elif schema.get("format") == "date-time":
                if datetime.fromisoformat(value.replace("Z", "+00:00")).tzinfo is None:
                    raise ValueError("missing zone")
        except ValueError:
            found.append(path + ": format")
    if type(value) in (int, float) and value < schema.get("minimum", float("-inf")):
        found.append(path + ": minimum")
    return found


def check_schema_keywords(schema):
    supported = {"$schema", "$id", "title", "description", "type", "required", "properties",
                 "additionalProperties", "const", "enum", "anyOf", "allOf", "if", "then",
                 "minItems", "maxItems", "uniqueItems", "items", "minLength", "maxLength",
                 "pattern", "format", "minimum"}
    unknown = set(schema) - supported
    if unknown:
        raise ValueError("Example checker does not support: " + str(unknown))
    for child in schema.get("properties", {}).values():
        check_schema_keywords(child)
    for key in ("anyOf", "allOf"):
        for child in schema.get(key, []):
            check_schema_keywords(child)
    for key in ("if", "then", "items"):
        if key in schema:
            check_schema_keywords(schema[key])


def run(project_root=None):
    json_files = list(ROOT.rglob("*.json"))
    for path in json_files:
        json.loads(path.read_text(encoding="utf-8"))
    tasks = load("02-TASKS.json")["tasks"]
    cases = load("03-ACCEPTANCE.json")["cases"]
    by_id = {t["id"]: t for t in tasks}
    assert len(by_id) == len(tasks), "Duplicate task IDs"
    case_ids = {c["id"] for c in cases}
    assert len(case_ids) == len(cases), "Duplicate acceptance IDs"
    visited, visiting = set(), set()
    def visit(task_id):
        assert task_id in by_id, "Missing task " + task_id
        assert task_id not in visiting, "Task dependency cycle"
        if task_id in visited:
            return
        visiting.add(task_id)
        for dependency in by_id[task_id]["dependsOn"]:
            visit(dependency)
        visiting.remove(task_id)
        visited.add(task_id)
    for task in tasks:
        visit(task["id"])
        assert set(task["acceptanceIds"]) == {c["id"] for c in cases if c["task"] == task["id"]}
    assert all(c["task"] in by_id for c in cases)
    for source in load("04-SOURCE-MANIFEST.json")["sources"]:
        assert re.fullmatch("[0-9a-f]{64}", source["sha256"]), "Invalid source SHA256"

    positive = 0
    for path in sorted((ROOT / "contracts").glob("*.schema.json")):
        contract = json.loads(path.read_text(encoding="utf-8"))
        check_schema_keywords(contract)
        example_name = path.name.replace(".schema.json", ".valid.json")
        result = errors(load("examples/" + example_name), contract)
        assert not result, str(result)
        positive += 1
    negative = 0
    for path in (ROOT / "examples").glob("*.invalid.json"):
        contract = load("contracts/" + path.name.split(".")[0] + ".schema.json")
        assert errors(json.loads(path.read_text(encoding="utf-8")), contract), "Invalid example was accepted"
        negative += 1
    html = (ROOT / "READING.html").read_text(encoding="utf-8")
    ids = set(re.findall(r'id="([^"]+)"', html))
    targets = re.findall(r'href="#([^"]+)"', html)
    assert all(target in ids for target in targets), "Broken HTML anchor"
    assert html.strip().endswith("</html>"), "Incomplete HTML"
    for target in re.findall(r'href="([^"#]+)"', html):
        if not target.startswith(("https://", "http://")):
            assert (ROOT / target).is_file(), "Broken package link " + target

    manifest_path = ROOT / "MANIFEST.sha256.json"
    if manifest_path.exists():
        manifest = load("MANIFEST.sha256.json")
        actual_names = {p.relative_to(ROOT).as_posix() for p in ROOT.rglob("*") if p.is_file() and p != manifest_path}
        assert actual_names == {item["path"] for item in manifest["files"]}, "Manifest file list differs"
        for item in manifest["files"]:
            path = ROOT / item["path"]
            assert hashlib.sha256(path.read_bytes()).hexdigest() == item["sha256"], "Changed package file: " + item["path"]
    if project_root:
        project = Path(project_root).resolve()
        changed = []
        for item in load("05-BASELINE-FILES.json")["files"]:
            path = project / item["path"]
            if not path.is_file() or hashlib.sha256(path.read_bytes()).hexdigest() != item["sha256"]:
                changed.append(item["path"])
        assert not changed, "Project differs from handoff baseline: " + ", ".join(changed)
    print(json.dumps({"packageValidation": "passed", "tasks": len(tasks), "acceptanceCases": len(cases),
                      "jsonFilesParsed": len(json_files), "validContractExamples": positive,
                      "invalidExamplesRejected": negative, "schemaCheckerScope": "bundled-keywords-only",
                      "productTestsExecuted": False, "projectBaselineChecked": bool(project_root)}, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--check-project", help="Optional: exact project root to compare with the recorded source hashes")
    args = parser.parse_args()
    run(args.check_project)
