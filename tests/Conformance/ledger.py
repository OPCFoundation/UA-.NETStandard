# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

"""Check companion CTT mappings, generate their report and reconcile ordinary NUnit executions."""

import argparse
import json
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict
from functools import lru_cache
from pathlib import Path

from catalog import HERE, ROOT, digest, load, require, unique_keys


REPORT = HERE / "readme.md"
LEDGER = HERE / "evidence.json"
STATES = ("implemented", "partial", "blocked", "missing", "unreviewed")
LANES = ("windows-net11.0", "linux-net11.0", "windows-net48")
GAP_TYPES = ("implementation", "automation", "external", "human", "specification", "specification-cost")
BANNER = """<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->
"""


def inventory(manifest):
    models = manifest["models"]
    blobs = subprocess.check_output(["git", "hash-object", "--", *models], cwd=ROOT, text=True).splitlines()
    for model, blob in zip(models, blobs, strict=True):
        require(blob == models[model], f"{model}: model changed; review the CTT edition")
    parts = manifest["sources"]
    require(set(file.stem for file in (HERE / "inventory").glob("*.json")) == parts.keys(),
            "Missing or unexpected inventory file")
    cases = {}
    for part, source in parts.items():
        path = HERE / "inventory" / f"{part}.json"
        require(digest(path.read_bytes()) == source["indexSha256"], f"{part}: stale or edited inventory")
        rows = load(path)["cases"]
        require(len(rows) == source["count"], f"{part}: unexpected source count")
        for case in rows:
            key = case["id"]
            require(key not in cases, f"Duplicate procedure: {key}")
            cases[key] = dict(case, part=part)
    for key, case in cases.items():
        for origin in case.get("splitFrom", []):
            require(origin in cases and origin != key, f"{key}: unknown split origin {origin}")
    return parts, cases


def pending_models(manifest):
    """Distinguish a changed build file from an upstream model not yet included in the build."""
    models = manifest["models"]
    pending = [path for path, target in manifest.get("targetModels", {}).items() if models.get(path) != target]
    for part, artifacts in manifest.get("requiredArtifacts", {}).items():
        require(part in manifest["sources"] and artifacts, f"Invalid artifact owner: {part}")
        for path, blob in artifacts.items():
            require(re.fullmatch(r"[0-9a-f]{40}", blob), f"Invalid artifact pin: {path}")
            if blob not in models.values():
                pending.append(f"{part}: {path}")
    return pending


def observations(case):
    return {f"E{i + 1}" for i in range(case["results"])} | {
        f"S{line}" for line in case.get("supplementLines", [])
    }


def check_gap(key, entry):
    reason = entry.get("gapType")
    issue = entry.get("issue")
    require(entry["status"] != "blocked" or reason in GAP_TYPES, f"{key}: missing blocker classification")
    if reason is not None:
        require(entry["status"] != "implemented" and reason in GAP_TYPES, f"{key}: invalid gap type")
    if reason in ("specification", "specification-cost"):
        require(isinstance(issue, str) and re.fullmatch(
            r"https://github\.com/OPCF-Members/(?:OPC12000-Metaverse|OPC30450-CloudIntegration|OPC10100-WoT)"
            r"/issues/[1-9]\d*", issue), f"{key}: missing specification issue")
    else:
        require(issue is None, f"{key}: unexpected specification issue")


@lru_cache(maxsize=None)
def source_text(filename):
    path = (ROOT / filename).resolve()
    require(path.is_relative_to(ROOT / "tests") and path.suffix == ".cs", f"Not a test source: {filename}")
    return path.read_text(encoding="utf-8-sig")


def test_location(test):
    return locate(test["file"], test["method"])


@lru_cache(maxsize=None)
def locate(filename, qualified):
    source = source_text(filename)
    namespace, fixture, method = qualified.rsplit(".", 2)
    require(re.search(rf"(?m)^\s*namespace\s+{re.escape(namespace)}(?=[\s;{{])", source) and
            all(re.search(rf"\bclass\s+{re.escape(name)}\b", source) for name in fixture.split("+")),
            f"{qualified}: fixture not found")
    matches = list(re.finditer(
        rf"(?m)^\s*public\s+(?:static\s+)?(?:async\s+)?[\w.<>]+\s+{re.escape(method)}\s*\(", source))
    require(len(matches) == 1, f"{qualified}: ambiguous or missing method")
    line = source.count("\n", 0, matches[0].end()) + 1
    return line, digest(source.encode())


def attributes_before(source, line):
    lines = source.splitlines()
    start = line - 1
    while start and lines[start - 1].rstrip().endswith("]"):
        start -= 1
        while start and not lines[start].lstrip().startswith("["):
            start -= 1
    return "\n".join(lines[start:line - 1])


def test_attributes(test):
    line, _ = test_location(test)
    return attributes_before(source_text(test["file"]), line)


def windows_only(test):
    if '[Platform("Win")]' in test_attributes(test):
        return True
    source = source_text(test["file"])
    fixture = test["method"].split(".")[-2].split("+")[-1]
    declaration = re.search(rf"\bclass\s+{re.escape(fixture)}\b", source)
    return declaration is not None and '[Platform("Win")]' in attributes_before(
        source, source.count("\n", 0, declaration.start()) + 1)


def named_variants(test, names):
    """NUnit stores explicit TestName and SetName labels in both TRX name fields."""
    attributes = test_attributes(test)
    declared = set(re.findall(r'\bTestName\s*=\s*"([^"]+)"', attributes))
    template = test.get("nameTemplate")
    if template:
        require("TestCaseSource(" in attributes and f'.SetName($"{template}")' in source_text(test["file"]),
                f"{test['method']}: custom display name template not found")
        match = re.fullmatch(r"([^{]*)\{[^{}]+\}([^}]*)", template)
        require(match and any(match.groups()), f"{test['method']}: ambiguous display name template")
        prefix, suffix = match.groups()
        declared.update(name for name in names if name.startswith(prefix) and name.endswith(suffix)
                        and len(name) > len(prefix) + len(suffix))
    require(set(names) <= declared, f"{test['method']}: a variant refers to a different method")


def test_keys(test):
    fixture, method = test["method"].rsplit(".", 1)
    fixtures = test.get("fixtures", [fixture])
    require(isinstance(fixtures, list) and fixtures and all(isinstance(f, str) and
            (f == fixture or (f.startswith(fixture + "(") and f.endswith(")"))) for f in fixtures)
            and len(set(fixtures)) == len(fixtures), f"{test['method']}: invalid fixture variants")
    names = test.get("variants", [method])
    require(isinstance(names, list) and names and all(isinstance(n, str) and n for n in names)
            and len(set(names)) == len(names), f"{test['method']}: invalid or duplicate variants")
    aliases = [n for n in names if n != method and not n.startswith(method + "(")]
    if aliases:
        named_variants(test, aliases)
    project = test["project"]
    require(re.fullmatch(r"[\w.]+\.Tests", project) and
            (ROOT / "tests" / project / f"{project}.csproj").is_file(), f"Unknown managed test project: {project}")
    return [(project.casefold(), owner, name) for owner in fixtures for name in names]


def validate(cases, entries):
    require(cases.keys() == entries.keys(),
            f"Coverage keys differ from catalog: {sorted(cases.keys() ^ entries.keys())[:8]}")
    expected = defaultdict(set)
    owners = {}
    for key, case in cases.items():
        entry = entries[key]
        status = entry["status"]
        require(status in STATES, f"{key}: unknown status {status}")
        require(entry["source"] == case["sha256"], f"{key}: stale source evidence")
        require(bool(entry.get("gap", "").strip()) == (status != "implemented"), f"{key}: invalid gap disposition")
        check_gap(key, entry)
        require(bool(entry.get("owner", "").strip()), f"{key}: missing owner")
        tests = entry.get("tests", [])
        require(bool(tests) == (status in ("implemented", "partial")), f"{key}: incompatible evidence/status")
        covered = set()
        roles = set()
        for test in tests:
            _, sha = test_location(test)
            require(sha == test["fileSha256"], f"{key}: {test['file']} changed; review the assertions")
            for path, checksum in test.get("helpers", {}).items():
                require(digest(source_text(path).encode()) == checksum, f"{key}: stale assertion helper {path}")
            require(test["proves"].strip(), f"{key}: describe the observable assertion")
            require(test.get("change", "existing") in {"existing", "new", "enabled", "strengthened"},
                    f"{key}: invalid test origin")
            require(test["kind"] in {"model", "codec", "in-process", "session", "wire", "restart", "source"},
                    f"{key}: invalid evidence kind")
            items = test["observations"]
            require(isinstance(items, list) and (items or status == "partial") and
                    set(items) <= observations(case), f"{key}: unexpected observation(s) {items}")
            covered.update(items)
            require(test.get("roles") and all(role.strip() for role in test["roles"]), f"{key}: missing test role")
            roles.update(test["roles"])
            lanes = test["lanes"]
            require(isinstance(lanes, list) and all(isinstance(name, str) for name in lanes),
                    f"{key}: invalid test lanes")
            required = {"windows-net11.0", "linux-net11.0"}
            if "linux-net11.0" not in lanes and windows_only(test):
                required.remove("linux-net11.0")
            require(len(set(lanes)) == len(lanes) and required <= set(lanes) <= set(LANES),
                    f"{key}: invalid or missing test lanes")
            keys = test_keys(test)
            for variant in keys:
                require(owners.setdefault(variant, test["method"]) == test["method"],
                        f"{key}: ambiguous NUnit display name {variant}")
            for lane in test["lanes"]:
                expected[lane].update(keys)
        if status == "implemented":
            require(covered == observations(case), f"{key}: unproven results {observations(case) - covered}")
            require(entry.get("scenario", "").strip(), f"{key}: missing role, fixture and sequence review")
            require(roles and set(case.get("roles", [])) <= roles, f"{key}: missing role evidence")
    require(expected, "The ledger has no test evidence")
    return expected


def compare(previous, current, *, revised=(), introduced=()):
    """Guard each previous observation, including partial tests and individual parameter variants."""
    def covered(entry, include_observations=True):
        return {(test["project"], test["method"], fixture, variant, point, lane, role, test["kind"])
                for test in entry.get("tests", []) for variant in test.get("variants", [""])
                for fixture in test.get("fixtures", [""])
                for point in ([None, *test["observations"]] if include_observations else [None])
                for lane in test["lanes"] for role in test["roles"]}

    for key, old in previous.items():
        require(key in current, f"{key}: disappeared from ledger")
        new = current[key]
        if key not in revised:
            require(old["source"] == new["source"], f"{key}: source drift requires catalog review")
            require(old["status"] != "implemented" or new["status"] == "implemented", f"{key}: reopened")
        require(old["status"] == "unreviewed" or new["status"] != "unreviewed", f"{key}: lost review")
        # E numbers belong to one edition. Keep executing the old tests even when their ordinals no longer apply.
        require(covered(old, key not in revised) <= covered(new),
                f"{key}: lost a mapped observation, variant, role or platform")
    for key in current.keys() - previous.keys():
        require(current[key]["status"] == "implemented" or
                (key in introduced and current[key]["status"] != "unreviewed"),
                f"{key}: new procedure is not automated")


def compare_editions(previous_data, old_pins, current_pins, entries, transition, base=None):
    """Only apply the reviewed crosswalk to its exact pair of source manifests and original ledger."""
    previous = json.loads(previous_data, object_pairs_hook=unique_keys)["cases"]
    if old_pins == current_pins:
        compare(previous, entries)
        return
    target = transition["toSources"]
    transition = transition.get("checkpoints", {}).get(digest(old_pins), transition)
    expected = transition.get("stackEvidence", {}).get(base, transition["fromEvidence"])
    require(digest(old_pins) == transition["fromSources"] and digest(current_pins) == target
            and digest(previous_data) == expected,
            "Changed source pins or evidence require a fresh baseline review")
    revised = {key for key in entries.keys() & previous.keys()
               if entries[key]["source"] != previous[key]["source"]}
    require(revised == set(transition["revised"]), "Unreviewed procedure revision")
    introduced = entries.keys() - previous.keys()
    require(introduced == set(transition["introduced"]), "Unreviewed procedure addition")
    for key, changes in transition.get("replacements", {}).items():
        originals = {test["method"]: test for test in previous[key]["tests"]}
        require(changes and len(set(changes.values())) == len(changes),
                f"{key}: ambiguous test replacements")
        for method, replacement in changes.items():
            require(method in originals and replacement not in originals, f"{key}: invalid test replacement")
            originals[method]["method"] = replacement
    for key, changes in transition.get("variantReplacements", {}).items():
        require(key in revised, f"{key}: unchanged procedure cannot retire variants")
        originals = {test["method"]: test for test in previous[key]["tests"]}
        for method, mapping in changes.items():
            test = originals[method]
            require(set(test.get("variants", [""])) == mapping.keys(), f"{key}: incomplete variant crosswalk")
            require(all(value is None or isinstance(value, str) and value or
                        isinstance(value, list) and value and all(isinstance(v, str) and v for v in value)
                        for value in mapping.values()), f"{key}: invalid replacement variant")
            retained = [name for replacement in mapping.values() if replacement is not None
                        for name in (replacement if isinstance(replacement, list) else [replacement])]
            require(retained and len(retained) == len(set(retained)), f"{key}: ambiguous variant crosswalk")
            if None in mapping.values():
                require(transition["retirementReasons"].get(method, "").strip(),
                        f"{key}: missing retirement reason")
            test["variants"] = retained
    compare(previous, entries, revised=revised, introduced=introduced)


def check_base(base, entries):
    require(re.fullmatch(r"[0-9a-f]{40}(?:[0-9a-f]{24})?", base), "Expected the immutable base commit")
    # A base revision from before the move stores the ledger and its pins one level deeper.
    for directory in (HERE, HERE / "CompanionCtt"):
        relative = (directory / LEDGER.name).relative_to(ROOT).as_posix()
        if not subprocess.check_output(["git", "ls-tree", base, "--", relative], cwd=ROOT):
            continue
        data = subprocess.check_output(["git", "show", f"{base}:{relative}"], cwd=ROOT)
        pins = (directory / "sources.json").relative_to(ROOT).as_posix()
        old = subprocess.check_output(["git", "show", f"{base}:{pins}"], cwd=ROOT)
        compare_editions(data, old, (HERE / "sources.json").read_bytes(), entries, load(HERE / "transition.json"), base)
        return


def trx_results(path, wanted):
    """Resolve exact display variants through TestDefinitions, including skipped/not-executed rows."""
    root = ET.parse(path).getroot()
    definitions = {}
    for unit in root.findall("./{*}TestDefinitions/{*}UnitTest"):
        method = unit.find("{*}TestMethod")
        if method is None:
            continue
        assembly = Path(method.get("codeBase", unit.get("storage", "")).replace("\\", "/")).stem
        key = (assembly.casefold(), method.get("className"), method.get("name"))
        if key in wanted:
            require(unit.get("id") not in definitions, f"{path}: duplicate mapped definition")
            definitions[unit.get("id")] = key
    for result in root.findall(".//{*}UnitTestResult"):
        key = definitions.get(result.get("testId"))
        if key:
            require(result.get("testName") == key[2], f"{path}: ambiguous variant {key}")
            yield [*key, result.get("outcome")]


def receipt(results, lane, revision, run, expected, shard=None):
    require(results.is_dir(), f"No result directory: {results}")
    wanted = expected.get(lane, set())
    rows = []
    if wanted:
        projects = {name for name, _, _ in wanted}
        for trx in sorted(results.rglob("*.trx")):
            if trx.parent.name.endswith(".Tests") and trx.parent.name.casefold() not in projects:
                continue
            rows.extend(trx_results(trx, wanted))
    return {"revision": revision, "run": run, "lane": lane, "shard": shard, "tests": rows}


def reconcile(receipts, expected, revision, run, shards=None, *, only_lane=None):
    if only_lane is not None:
        require(expected.get(only_lane) and all(r["lane"] == only_lane for r in receipts),
                "Lane reconciliation requires one nonempty test lane")
        expected = {only_lane: expected[only_lane]}
    actual = defaultdict(list)
    seen = set()
    for report in receipts:
        require(report["revision"] == revision and report["run"] == run, "Stale run or tested revision")
        lane = report["lane"]
        require(lane in LANES, f"Unknown test lane: {lane}")
        shard = report.get("shard")
        if shards is not None or shard is not None:
            require(isinstance(shard, str) and shard.startswith(lane + "-"), f"Wrong shard for {lane}: {shard}")
            require(shard not in seen, f"Duplicate shard receipt: {shard}")
            seen.add(shard)
        for project, fixture, display, outcome in report["tests"]:
            require((project, fixture, display) in expected.get(lane, set()),
                    f"{lane}: unexpected evidence for {fixture}.{display}")
            actual[(lane, project, fixture, display)].append(outcome)
    if shards is not None:
        required = [name for name in shards if not name.startswith("macos-")]
        require(required and len(required) == len(set(required)) and set(required) == seen,
                f"Shard receipts differ from the test matrix: {sorted(set(required) ^ seen)}")
    errors = []
    for lane, tests in expected.items():
        for test in sorted(tests):
            outcomes = actual[(lane, *test)]
            if outcomes != ["Passed"]:
                errors.append(f"{lane}: {test} -> {outcomes or 'missing'}")
    require(not errors, "Missing, duplicate or non-passing evidence:\n" + "\n".join(errors))
    return sum(len(tests) for tests in expected.values())


def execution_report(entries, receipts, revision, run):
    """Join reconciled results to individual procedures without promoting partial evidence."""
    by_key = {(report["lane"], project, fixture, name): (report.get("shard"), outcome)
              for report in receipts for project, fixture, name, outcome in report["tests"]}
    implemented = {}
    remaining = {}
    for key, entry in entries.items():
        rows = []
        for test in entry.get("tests", []):
            for project, fixture, name in test_keys(test):
                for lane in test["lanes"]:
                    shard, outcome = by_key[lane, project, fixture, name]
                    rows.append({"project": test["project"], "fixture": fixture, "name": name,
                                 "lane": lane, "shard": shard, "outcome": outcome,
                                 "change": test.get("change", "existing"),
                                 "observations": test["observations"]})
        if entry["status"] == "implemented":
            implemented[key] = rows
        else:
            remaining[key] = {"status": entry["status"], "owner": entry["owner"],
                              "gap": entry["gap"], "supporting": rows}
            for field in ("gapType", "issue"):
                if field in entry:
                    remaining[key][field] = entry[field]
    return {"revision": revision, "run": run, "implemented": implemented, "open": remaining}


def escape(value):
    return value.replace("|", "&#124;").replace("\n", " ")


def case_row(source, case, entry):
    url = f"https://github.com/{source['repository']}/blob/{source['commit']}/{source['path']}#L{case['line']}"
    evidence = []
    if "amendmentLine" in case:
        amendment = source["amendment"]
        link = (f"https://github.com/{source['repository']}/blob/{amendment['commit']}/"
                f"{amendment['path']}#L{case['amendmentLine']}")
        evidence.append(f"[Amended trial]({link})")
    for test in entry.get("tests", []):
        line, _ = test_location(test)
        label = ".".join(test["method"].split(".")[-2:])
        link = f"[`{label}`](../../../{test['file']}#L{line})"
        variants = f"; {len(test['variants'])} variants" if "variants" in test else ""
        if "fixtures" in test:
            variants += f"; {len(test['fixtures'])} fixtures"
        points = ", ".join(test["observations"]) or "supporting only"
        origin = test.get("change", "existing")
        detail = f"{origin}; {test['kind']}; {points}{variants}"
        evidence.append(f"{link} ({detail}): {escape(test['proves'])}")
    if case.get("splitFrom"):
        evidence.append("Split from " + ", ".join(case["splitFrom"]))
    if entry.get("gap"):
        label = entry.get("gapType")
        if entry.get("issue"):
            label = f"[{label}]({entry['issue']})"
        evidence.append((f"{label}: " if label else "") + escape(entry["gap"]))
    return f"| [{case['id']}]({url}) | {entry['status']} | {escape(entry['owner'])} | {'<br>'.join(evidence)} |"


def reports(parts, cases, entries, pending_models=()):
    interop = sum(key.startswith("CIT-") for key in cases)
    index = [BANNER, "# Companion CTT coverage", "",
             "Generated from the [procedure inventory](inventory/) and [test ledger](evidence.json).",
             "These are SDK regression tests, not certification results. Source links require member access.",
             "An implementation mapping is not a run result. CI separately checks the exact passing test variants.",
             f"The {len(cases):,} procedures include {len(cases) - interop:,} CTT cases and "
             f"{interop} Vision interoperability cases.",
             "Test origins are relative to the initial coverage audit (`59a80cb1`). Enabled tests were",
             "previously outside the ordinary test suite. The CI execution artifact records outcomes by case.",
             ""]
    if pending_models:
        index.extend(["**Model alignment pending.** These inputs differ from the target edition or are missing.",
                      "Strict acceptance requires the reviewed target bytes.", ""])
        index.extend(f"- `{path}`" for path in pending_models)
        index.append("")
    index.extend(["| Specification | Total | Implemented | Partial | Blocked | Missing | Unreviewed |",
                  "|---|---:|---:|---:|---:|---:|---:|"])
    for part, source in parts.items():
        rows = [row for row in cases.values() if row["part"] == part]
        counts = Counter(entries[row["id"]]["status"] for row in rows)
        title = f"{source['document']} ({part})"
        index.append(f"| [{title}](inventory/{part}.md) | {len(rows)} | " +
                     " | ".join(str(counts[state]) for state in STATES) + " |")
        lines = [BANNER, f"# {title}", "", f"[All catalogs](../{REPORT.name}) | Source `{source['commit']}`",
                 "", "E numbers identify expected results; S numbers identify supplementary source lines.",
                 "A mapping on a partial case covers only the observations described, not the full procedure.",
                 "Supporting checks run in CI but do not establish a complete numbered result."]
        for field, label in (("units", "Conformance unit"), ("roles", "Declared role")):
            groups = defaultdict(Counter)
            for row in rows:
                for name in row.get(field, []):
                    groups[name][entries[row["id"]]["status"]] += 1
            if groups:
                lines.extend(["", f"## {label} breakdown", "", "Groups can overlap. Only explicit selectors are listed.",
                              "", f"| {label} | Implemented | Open |", "|---|---:|---:|"])
                for name, counts_by_group in sorted(groups.items()):
                    total = sum(counts_by_group.values())
                    lines.append(f"| {name} | {counts_by_group['implemented']} | {total - counts_by_group['implemented']} |")
        for heading, implemented in (("Implemented tests", True), ("Open procedures", False)):
            lines.extend(["", f"## {heading}", ""])
            selected = [row for row in rows if (entries[row["id"]]["status"] == "implemented") == implemented]
            if selected:
                lines.extend(["| Case | Status | Owner | Assertion evidence or remaining work |", "|---|---|---|---|"])
                lines.extend(case_row(source, row, entries[row["id"]]) for row in selected)
            else:
                lines.append("None.")
        yield HERE / "inventory" / f"{part}.md", "\n".join(lines) + "\n"
    counts = Counter(entry["status"] for entry in entries.values())
    index.append(f"| **All** | **{len(cases)}** | " +
                 " | ".join(f"**{counts[state]}**" for state in STATES) + " |")
    index.extend(["", "Partial tests have some assertion evidence. Blocked cases require an unavailable",
                  "prerequisite. Missing cases have no sufficient test. Unreviewed cases have not yet been",
                  "matched to assertions; they are neither passes nor proven absences. All four remain open.",
                  "", "See [maintaining this ledger](../../docs/DeveloperGuide.md#companion-ctt-evidence)."])
    yield REPORT, "\n".join(index) + "\n"


def accept(entries, executed, pending_models=()):
    require(not pending_models, f"Strict acceptance: unaligned model inputs: {list(pending_models)}")
    open_cases = [key for key, entry in entries.items() if entry["status"] != "implemented"]
    require(not open_cases,
            f"Strict acceptance: {len(open_cases)} open cases. See {REPORT.relative_to(ROOT).as_posix()}.")
    require(executed, "Strict acceptance requires current passing execution evidence")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--write", action="store_true", help="regenerate the checked-in Markdown")
    parser.add_argument("--base", help="compare to the trusted base SHA")
    parser.add_argument("--strict", action="store_true", help="require all cases and run evidence")
    parser.add_argument("--trx", type=Path, help="produce a receipt from this shard's TRX directory")
    parser.add_argument("--lane", choices=LANES)
    parser.add_argument("--shard", help="test matrix entry ID for this receipt")
    parser.add_argument("--shards", type=json.loads, help="JSON array of expected matrix entry IDs")
    parser.add_argument("--output", type=Path, help="receipt file")
    parser.add_argument("--receipts", type=Path, help="validate all current run receipts")
    parser.add_argument("--execution-report", type=Path, help="save per-case outcomes after reconciliation")
    parser.add_argument("--revision", help="tested commit SHA")
    parser.add_argument("--run", help="test run identifier")
    args = parser.parse_args()
    manifest = load(HERE / "sources.json")
    parts, cases = inventory(manifest)
    pending = pending_models(manifest)
    entries = load(LEDGER)["cases"]
    expected = validate(cases, entries)
    if args.base:
        check_base(args.base, entries)
    require(not (args.trx and args.receipts), "Collect and reconcile in separate commands")
    require(not args.lane or args.trx or args.receipts, "A lane requires TRX or receipt input")
    require(not (args.strict and args.lane), "Strict acceptance requires all lanes")
    require(not (args.execution_report and args.lane), "A complete execution report requires all lanes")
    require(not args.execution_report or args.receipts, "The execution report requires --receipts")
    require(args.shards is None or (args.receipts and isinstance(args.shards, list) and
            all(isinstance(name, str) for name in args.shards)), "Supply matrix IDs with --receipts")
    if args.trx or args.receipts:
        require(args.revision and args.run, "Supply --revision and --run with execution results")
        head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
        require(args.revision == head, "Tested revision does not match the checkout")
    if args.trx:
        require(args.lane and args.output, "TRX collection requires --lane and --output")
        report = receipt(args.trx, args.lane, args.revision, args.run, expected, args.shard)
        args.output.write_text(json.dumps(report) + "\n", encoding="utf-8")
        print(f"{args.lane}: collected {len(report['tests'])} mapped results")
    else:
        for path, text in reports(parts, cases, entries, pending):
            if args.write:
                path.parent.mkdir(exist_ok=True)
                path.write_text(text, encoding="utf-8")
            else:
                require(path.read_text(encoding="utf-8") == text, f"{path}: stale report; run ledger.py --write")
    executed = 0
    if args.receipts:
        receipts = [load(path) for path in sorted(args.receipts.rglob("*.json"))]
        require(receipts, "Missing test receipts")
        executed = reconcile(receipts, expected, args.revision, args.run, args.shards, only_lane=args.lane)
        print(f"Verified {executed} passing test variants for {args.lane or 'all required lanes'}")
        if args.execution_report:
            report = execution_report(entries, receipts, args.revision, args.run)
            args.execution_report.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    counts = Counter(entry["status"] for entry in entries.values())
    print(f"{len(entries)} procedures: " + ", ".join(f"{counts[state]} {state}" for state in STATES))
    if pending:
        print(f"{len(pending)} model inputs differ from the target edition; strict acceptance is blocked.")
    if args.strict:
        accept(entries, executed, pending)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, ET.ParseError, subprocess.CalledProcessError) as error:
        sys.exit(f"Companion CTT: {error}")
