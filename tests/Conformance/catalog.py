# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

"""Extract identifiers and observation coordinates, never text, from the pinned catalogs."""

import argparse
import hashlib
import json
import re
import subprocess
from pathlib import Path


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
LICENSE = {
    "SPDX-FileCopyrightText": "Copyright (c) 2005-2026, OPC Federation AISBL",
    "SPDX-License-Identifier": "MIT",
}
CASE = re.compile(r"(?:CTT-[A-Za-z0-9*-]+-\d{2,3}|CIT-VIS-[A-Za-z0-9-]+-\d{2}|XREG-CTT-\d{3})")


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def unique_keys(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"Duplicate key: {key}")
        result[key] = value
    return result


def load(file):
    return json.loads(file.read_bytes(), object_pairs_hook=unique_keys)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def cells(line):
    return [value.strip() for value in re.split(r"(?<!\\)\|", line.strip())[1:-1]]


def table_cases(lines):
    """A table row is one procedure. Numbered fragments in prose are not independent steps."""
    section = ""
    width = None
    for number, line in enumerate(lines, 1):
        if line.startswith(("## ", "### ")):
            section = line.split(" ", 1)[1].replace("*", "")
        if not line.startswith("|"):
            continue
        row = cells(line)
        if row and row[0] == "Test case":
            require(row[-1] == "Expected result" and len(row) in (4, 5), f"Unexpected header at {number}")
            width = len(row)
            continue
        if not row or not row[0].startswith(("CTT-", "CIT-", "XREG-CTT-")):
            continue
        raw = row[0].removesuffix(" (negative)")
        require(CASE.fullmatch(raw) and len(row) == width and all(row), f"Malformed case at {number}")
        key = raw.replace("*", "")
        case = {"id": key, "line": number, "sha256": digest(line.encode()), "results": 1}
        if key != raw:
            case["rawId"] = raw
        if raw != row[0]:
            case["negative"] = True
        if key.startswith("CTT-"):
            case["units"] = [section or key[4:].rsplit("-", 1)[0]]
            if key in ("CTT-AI-Transfer-01", "CTT-AI-Transfer-05", "CTT-AI-Transfer-10"):
                case["units"].append("AI-Invoke")
        elif key.startswith("CIT-"):
            case["roles"] = ["Consumer"]
            # Supplementary consumer observations do not qualify the Server facet.
            case["units"] = []
        elif section.startswith("XREG-"):
            case["units"] = [section]
        elif key == "XREG-CTT-216":
            case["units"] = ["XREG-DocumentLocator"]
        elif key == "XREG-CTT-217":
            case["units"] = ["XREG-EventsCapability"]
        elif key == "XREG-CTT-218":
            case["units"] = ["XREG-CorrelatedWrite"]
        elif key == "XREG-CTT-182":
            case["units"] = []
        else:
            raise ValueError(f"{key}: unresolved conformance unit")
        # Keep the cells separate even in a one-line table with a combined setup/action column.
        case["columns"] = width
        yield case


def numbered(lines, start, stop):
    items = []
    for offset in range(start, stop):
        match = re.match(r"^(\d+)\.\s+\S", lines[offset])
        if match:
            require(int(match[1]) == len(items) + 1, f"Numbering mismatch on line {offset + 1}")
            items.append(offset + 1)
    require(items, f"Empty procedure or expected results after line {start}")
    return items


def wot_cases(lines):
    headings = [i for i, line in enumerate(lines) if re.match(r"^#{1,4} ", line)]
    for start, end in zip(headings, headings[1:] + [len(lines)]):
        if not lines[start].startswith("#### "):
            continue
        fields = {}
        for index in range(start + 1, end):
            row = cells(lines[index])
            if row and row[0] in ("Identifier", "Role", "Conformance units", "Initial state", "Fixture",
                                  "Cleanup", "Applies when", "Split from", "Server contract",
                                  "Client contract", "Consumer contract", "Purpose"):
                require(len(row) == 2 and row[1] and row[0] not in fields, f"Bad metadata at {index + 1}")
                fields[row[0]] = (index + 1, row[1])
        required = {"Identifier", "Role", "Conformance units", "Fixture", "Initial state", "Cleanup"}
        require(required <= fields.keys(), f"Incomplete case at {start + 1}: {required - fields.keys()}")
        line, raw = fields["Identifier"]
        key = raw.strip("`")
        require(CASE.fullmatch(key), f"Invalid identifier at {line}")
        section = lines[start:end]
        require(section.count("Procedure:") == section.count("Expected results:") == 1,
                f"{key}: expected one procedure and one result block")
        procedure = start + section.index("Procedure:")
        expected = start + section.index("Expected results:")
        steps = numbered(lines, procedure + 1, expected)
        results = numbered(lines, expected + 1, end)
        units = [entry.strip("`* ") for entry in fields["Conformance units"][1].split(",")]
        roles = [entry.strip() for entry in fields["Role"][1].split(",")]
        require(all(re.fullmatch(r"[\w:.-]+", name) for name in units), f"{key}: unexpected CU")
        require(all(re.fullmatch(r"[A-Za-z ]+", role) for role in roles), f"{key}: unexpected role")
        case = {
            "id": key, "line": line, "sha256": digest("\n".join(section).strip().encode()),
            "units": [] if units == ["None"] else units, "roles": roles,
            "fields": {name: value[0] for name, value in fields.items()
                       if name not in ("Identifier", "Conformance units", "Role")},
            "procedureLines": steps, "expectedLines": results, "results": len(results),
        }
        if "Split from" in fields:
            origins = re.findall(r"\[([^]]+)\]\(", fields["Split from"][1])
            require(origins and all(CASE.fullmatch(origin) and origin != key for origin in origins),
                    f"{key}: invalid split reference")
            case["splitFrom"] = origins
        yield case


def extract(source, data, amendment_data=None):
    require(digest(data) == source["sha256"], f'{source["path"]}: source SHA-256 mismatch')
    blob = subprocess.check_output(["git", "hash-object", "--stdin"], input=data).decode().strip()
    require(blob == source["blob"], f'{source["path"]}: git blob mismatch')
    lines = data.decode("utf-8-sig").splitlines()
    wot = source["path"].startswith("source/WoT-")
    cases = list(wot_cases(lines) if wot else table_cases(lines))
    prefix = r"^\s*\|\s*Identifier\s*\|" if wot else r"^\s*\|\s*`?(?:CTT-|CIT-|XREG-CTT-)"
    anchors = [n for n, line in enumerate(lines, 1) if re.match(prefix, line)]
    require(anchors == [case["line"] for case in cases], f'{source["path"]}: unconsumed definition')
    require(len(cases) == len({c["id"] for c in cases}) == source["count"],
            f'{source["path"]}: missing, duplicate or unexpected IDs')
    for key, anchors in source.get("supplements", {}).items():
        case = next((c for c in cases if c["id"] == key), None)
        require(case and anchors and anchors == sorted(set(anchors)) and
                all(0 < n <= len(lines) and lines[n - 1].strip() for n in anchors),
                f"{key}: invalid supplementary observation")
        case["supplementLines"] = anchors
        # The row alone is insufficient when independently asserted outcomes live outside it.
        case["sha256"] = digest(json.dumps(
            [case["sha256"], [(n, lines[n - 1]) for n in anchors]], ensure_ascii=False).encode())
    by_id = {case["id"]: case for case in cases}
    for control in source.get("controls", []):
        first, last = control["lines"]
        require(0 < first <= last <= len(lines) and lines[first - 1].strip() and lines[last - 1].strip(),
                f'{source["path"]}: invalid control range {first}-{last}')
        require(control["cases"], f'{source["path"]}: unassigned control at {first}')
        for key in control["cases"]:
            require(key in by_id, f"{key}: unknown control case")
            ranges = by_id[key].setdefault("controls", [])
            require(control["lines"] not in ranges, f"{key}: duplicate control range at {first}")
            ranges.append(control["lines"])
    for case in cases:
        if "controls" in case:
            # A changed prerequisite can invalidate a result even when the procedure row is identical.
            controls = [lines[first - 1:last] for first, last in case["controls"]]
            case["sha256"] = digest(json.dumps([case["sha256"], controls], ensure_ascii=False).encode())
    # Independent draft branches can amend existing trials while adding other cases on the base.
    # Bind both original rows, with their own controls and coordinates, to a single case identity.
    amendment = source.get("amendment")
    if amendment is not None:
        require(amendment_data is not None, "Missing pinned amendment catalog")
        amended = {case["id"]: case for case in extract(amendment, amendment_data)}
        keys = amendment["cases"]
        require(keys and len(set(keys)) == len(keys) and set(keys) <= amended.keys() <= by_id.keys(),
                "Unknown or duplicate amended procedure")
        for key in keys:
            case = by_id[key]
            trial = amended[key]
            require(trial["results"] == case["results"] == 1 and "columns" in trial and "columns" in case,
                    f"{key}: amendment requires a table trial")
            case["amendmentLine"] = trial["line"]
            case["sha256"] = digest(bytes.fromhex(case["sha256"]) + bytes.fromhex(trial["sha256"]))
    return cases


def render(cases):
    rows = ",\n".join("    " + json.dumps(row, ensure_ascii=True) for row in cases)
    return json.dumps(LICENSE, indent=2)[:-2] + ',\n  "cases": [\n' + rows + "\n  ]\n}\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archives", type=Path, help="external directory containing <part>.md at the locked revisions")
    parser.add_argument("--write", action="store_true", help="regenerate the source indexes, not review evidence")
    args = parser.parse_args()
    manifest = load(HERE / "sources.json")
    generated = {}
    for part, source in manifest["sources"].items():
        data = (args.archives / f"{part}.md").read_bytes()
        amendment = (args.archives / f"{part}.amendment.md").read_bytes() if "amendment" in source else None
        text = render(extract(source, data, amendment))
        generated[HERE / "inventory" / f"{part}.json"] = text
        require(digest(text.encode()) == source["indexSha256"], f"{part}: changed index {digest(text.encode())}")
    for path, text in generated.items():
        if args.write:
            path.parent.mkdir(exist_ok=True)
            path.write_text(text, encoding="utf-8", newline="\n")
        else:
            require(path.read_bytes() == text.encode(), f"{path}: stale index")
    print(f"Verified {len(generated)} source catalogs.")


if __name__ == "__main__":
    main()
