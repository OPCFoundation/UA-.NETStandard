# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

"""Run with python -B -m unittest discover -s tests/Conformance."""

import copy
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import catalog
import ledger


class CatalogTests(unittest.TestCase):
    def test_table_formats_preserve_original_ids_and_not_profile_mentions(self):
        lines = [
            "| Profile | Units | Test cases |",
            "| Example | Unit | CTT-OU-WoTPubSub-Renderer-01 |",
            "### OU-WoTPubSub-*Renderer*",
            "| Test case | Requirement | Setup and procedure | Expected result |",
            r"| CTT-OU-WoTPubSub-*Renderer*-01 | reference | x \| y | observed |",
            "## XREG-Events",
            "| XREG-CTT-123 (negative) | reference | trial | error |",
            "| Test case | Requirement | Preconditions | Procedure | Expected result |",
            "| CIT-VIS-RobotIntent-02 | reference | setup | trial | observed |",
            "| CIT-VIS-Events-01 | reference | setup | trial | observed |",
            "| CIT-VIS-Images-01 | reference | setup | trial | observed |",
        ]
        rows = list(catalog.table_cases(lines))
        self.assertEqual([r["id"] for r in rows], [
            "CTT-OU-WoTPubSub-Renderer-01", "XREG-CTT-123", "CIT-VIS-RobotIntent-02",
            "CIT-VIS-Events-01", "CIT-VIS-Images-01"])
        self.assertEqual(rows[0]["rawId"], "CTT-OU-WoTPubSub-*Renderer*-01")
        self.assertTrue(rows[1]["negative"])
        self.assertEqual(rows[2]["columns"], 5)
        for case in rows[2:]:
            self.assertEqual(case["units"], [])
            self.assertEqual(case["roles"], ["Consumer"])
        with self.assertRaisesRegex(ValueError, "Malformed"):
            list(catalog.table_cases(lines + ["| CIT-VIS-Events-1 | reference | setup | trial | observed |"]))
        with self.assertRaisesRegex(ValueError, "Malformed"):
            list(catalog.table_cases(lines + ["| CTT-Unexpected-01 | reference | trial | observed |"]))

    def test_amendment_binds_its_own_controls_without_dropping_other_branch_additions(self):
        def pin(data, count):
            return {"path": "example", "sha256": catalog.digest(data), "count": count,
                    "blob": subprocess.check_output(["git", "hash-object", "--stdin"], input=data).decode().strip()}
        header = b"| Test case | Requirement | Procedure | Expected result |\n"
        base = header + b"| CTT-A-01 | A | trial | first |\n| CTT-A-02 | B | trial | second |\n"
        update = header + b"| CTT-A-01 | A | trial | changed |\ncontrol\n"
        source = pin(base, 2)
        original = catalog.extract(source, base)
        source["amendment"] = dict(pin(update, 1), cases=["CTT-A-01"],
                                   controls=[{"lines": [3, 3], "cases": ["CTT-A-01"]}])
        current = catalog.extract(source, base, update)
        self.assertEqual(current[1], original[1])
        self.assertEqual(current[0]["amendmentLine"], 2)
        self.assertNotEqual(current[0]["sha256"], original[0]["sha256"])
        with self.assertRaisesRegex(ValueError, "Missing pinned amendment"):
            catalog.extract(source, base)
        with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
            catalog.extract(source, base, update.replace(b"control", b"new control"))
        source["amendment"]["cases"] = ["CTT-A-02"]
        with self.assertRaisesRegex(ValueError, "Unknown or duplicate"):
            catalog.extract(source, base, update)

    def test_wot_numbering_roles_and_cleanup(self):
        lines = [
            "#### Case", "| Identifier | `CTT-WOTB-EXAMPLE-001` |", "| Role | Server, Client |",
            "| Conformance units | `First`, `Second` |", "| Initial state | before |",
            "| Fixture | setup |", "| Cleanup | after |", "Procedure:", "1. Call", "   continuation.",
            "Expected results:", "1. First", "2. Second", "### Index", "1. Reference",
        ]
        item, = catalog.wot_cases(lines)
        self.assertEqual(item["roles"], ["Server", "Client"])
        self.assertEqual(item["units"], ["First", "Second"])
        self.assertEqual(item["fields"]["Cleanup"], 7)
        self.assertEqual(item["procedureLines"], [9])
        self.assertEqual(item["expectedLines"], [12, 13])
        for index in (1, 6, 8, 11):
            with self.subTest(index=index), self.assertRaises(ValueError):
                list(catalog.wot_cases(lines[:index] + lines[index + 1:]))

    def test_duplicate_case_and_stale_source_fail_closed(self):
        data = b'{"CTT-A-01": {}, "CTT-A-01": {}}'
        with self.assertRaisesRegex(ValueError, "Duplicate key"):
            catalog.json.loads(data, object_pairs_hook=catalog.unique_keys)
        with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
            catalog.extract({"path": "fixture", "sha256": catalog.digest(data)}, data + b" ")

    def test_split_case_has_independent_role_contracts_and_unequal_step_counts(self):
        lines = [
            "#### Example", "| Identifier | `CTT-WOTB-EXAMPLE-003` |", "| Role | Client, Consumer |",
            "| Conformance units | None |", "| Fixture | pump |", "| Initial state | empty |",
            "| Client contract | first |", "| Consumer contract | second |",
            "| Split from | [CTT-WOTB-EXAMPLE-001](#one) and [CTT-WOTB-EXAMPLE-002](#two) |",
            "| Cleanup | remove |", "Procedure:", "1. Prepare", "2. Read", "Expected results:", "1. Value",
        ]
        case, = catalog.wot_cases(lines)
        self.assertEqual(case["splitFrom"], ["CTT-WOTB-EXAMPLE-001", "CTT-WOTB-EXAMPLE-002"])
        self.assertEqual(case["fields"]["Client contract"], 7)
        self.assertEqual(case["fields"]["Consumer contract"], 8)
        self.assertEqual(case["procedureLines"], [12, 13])
        self.assertEqual(case["expectedLines"], [15])
        lines[8] = "| Split from | [CTT-WOTB-EXAMPLE-003](#self) |"
        with self.assertRaisesRegex(ValueError, "split reference"):
            list(catalog.wot_cases(lines))

    def test_shared_controls_do_not_inflate_observation_counts(self):
        data = (b"Setup and independent control\n"
                b"| Test case | Requirement | Steps | Expected result |\n"
                b"| CTT-AI-Transfer-05 | target | invoke | observed |\n")
        control = {"lines": [1, 1], "cases": ["CTT-AI-Transfer-05"]}
        source = {"sha256": catalog.digest(data), "path": "test.md", "controls": [control], "count": 1}
        with patch.object(catalog.subprocess, "check_output", return_value=b"blob"):
            source["blob"] = "blob"
            case, = catalog.extract(source, data)
            self.assertEqual(case["units"], ["AI-Transfer", "AI-Invoke"])
            self.assertEqual(case["controls"], [[1, 1]])
            self.assertEqual(ledger.observations(case), {"E1"})
            revised = data.replace(b"independent control", b"paired control")
            changed, = catalog.extract({**source, "sha256": catalog.digest(revised)}, revised)
            self.assertNotEqual(case["sha256"], changed["sha256"])
            control["cases"].append("CTT-AI-Transfer-06")
            with self.assertRaisesRegex(ValueError, "unknown control case"):
                catalog.extract(source, data)


class EvidenceTests(unittest.TestCase):
    def setUp(self):
        self.cases = {"A": {"sha256": "catalog", "results": 2, "supplementLines": [55], "roles": ["Client"]}}
        self.entries = {"A": {
            "status": "implemented", "source": "catalog", "owner": "Fixture",
            "scenario": "Two consecutive reads of an unchanged value.",
            "tests": [{
                "project": "Opc.Ua.Types.Tests", "method": "Example.Fixture.Read",
                "file": "tests/Example.cs", "fileSha256": "test", "kind": "session", "roles": ["Client"],
                "observations": ["E1", "E2", "S55"], "proves": "Both reads return the same value.",
                "lanes": ["linux-net11.0", "windows-net11.0"], "variants": ["Read(True)", "Read(False)"],
            }],
        }}

    def test_validation_rejects_orphans_unproven_results_roles_and_stale_tests(self):
        with patch.object(ledger, "test_location", return_value=(1, "test")), \
                patch.object(ledger, "source_text", return_value="public void Read()"):
            required = ledger.validate(self.cases, self.entries)
            self.assertEqual(len(required["linux-net11.0"]), 2)
            with self.assertRaisesRegex(ValueError, "keys differ"):
                ledger.validate(self.cases, {})
            for key, value in [("fileSha256", "old"), ("observations", ["E1", "S55"]),
                               ("observations", ["E1", "E2"]), ("roles", ["Server"]),
                               ("variants", ["Other(1)"]), ("lanes", []), ("lanes", ["windows-net11.0"])]:
                with self.subTest(key=key, value=value), self.assertRaises(ValueError):
                    changed = copy.deepcopy(self.entries)
                    changed["A"]["tests"][0][key] = value
                    ledger.validate(self.cases, changed)

    def test_named_variants_require_reviewed_source_and_unambiguous_owner(self):
        source = """namespace Example
        {
            public class Fixture
            {
                [TestCase(true, TestName = "Enabled")]
                public void Read(bool enabled) { }
                [TestCaseSource(nameof(Values))]
                public void List(int id) { }
                public TestCaseData Case(int id) => new TestCaseData(id).SetName($"Item_{id}");
            }
        }"""
        test = self.entries["A"]["tests"][0]
        with patch.object(ledger, "source_text", return_value=source):
            test.update(variants=["Enabled"])
            self.assertEqual(ledger.test_keys(test)[0][-1], "Enabled")
            test.update(method="Example.Fixture.List")
            with self.assertRaisesRegex(ValueError, "different method"):
                ledger.test_keys(test)
            test.update(variants=["Item_1"], nameTemplate="Item_{id}")
            self.assertEqual(ledger.test_keys(test)[0][-1], "Item_1")
            test.update(nameTemplate="{id}")
            with self.assertRaisesRegex(ValueError, "template"):
                ledger.test_keys(test)

    def test_new_coverage_cannot_pay_for_a_lost_variant_or_result(self):
        changed = copy.deepcopy(self.entries)
        changed["B"] = copy.deepcopy(changed["A"])
        ledger.compare(self.entries, changed)
        changed["B"]["status"] = "partial"
        with self.assertRaisesRegex(ValueError, "new procedure"):
            ledger.compare(self.entries, changed)
        changed["B"]["status"] = "implemented"
        for key in ("variants", "observations", "lanes"):
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "lost a mapped"):
                reduced = copy.deepcopy(changed)
                reduced["A"]["tests"][0][key].pop()
                ledger.compare(self.entries, reduced)

    def test_edition_transition_is_bound_to_both_manifests_and_preserves_variant_execution(self):
        previous = catalog.json.dumps({"cases": self.entries}).encode()
        old, new = b"old manifest", b"new manifest"
        transition = {"fromSources": catalog.digest(old), "toSources": catalog.digest(new),
                  "fromEvidence": catalog.digest(previous), "revised": ["A"], "introduced": ["B"]}
        changed = copy.deepcopy(self.entries)
        changed["A"].update(source="changed", status="partial", gap="Recheck the new receipt.")
        changed["A"]["tests"][0]["observations"] = []
        changed["B"] = {"source": "added", "status": "missing", "gap": "Add the control."}
        ledger.compare_editions(previous, old, new, changed, transition)
        for args in ((previous, old, b"other"), (previous, b"other", new), (previous + b" ", old, new)):
            with self.subTest(args=args), self.assertRaisesRegex(ValueError, "baseline review"):
                ledger.compare_editions(*args, changed, transition)
        for field in ("revised", "introduced"):
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "Unreviewed"):
                ledger.compare_editions(previous, old, new, changed, {**transition, field: []})
        with self.assertRaisesRegex(ValueError, "source drift"):
            ledger.compare_editions(previous, new, new, changed, transition)
        changed["A"]["tests"][0]["method"] = "Example.Fixture.ReadRevised"
        with self.assertRaisesRegex(ValueError, "lost a mapped"):
            ledger.compare_editions(previous, old, new, changed, transition)
        transition["replacements"] = {"A": {"Example.Fixture.Read": "Example.Fixture.ReadRevised"}}
        ledger.compare_editions(previous, old, new, changed, transition)
        changed["A"]["tests"][0]["variants"].pop()
        with self.assertRaisesRegex(ValueError, "lost a mapped"):
            ledger.compare_editions(previous, old, new, changed, transition)

    def test_specification_blocker_requires_an_owner_issue(self):
        with self.assertRaisesRegex(ValueError, "blocker classification"):
            ledger.check_gap("A", {"status": "blocked"})
        entry = {"status": "blocked", "gapType": "specification"}
        with self.assertRaisesRegex(ValueError, "missing specification issue"):
            ledger.check_gap("A", entry)
        entry["issue"] = "https://github.com/OPCF-Members/OPC10100-WoT/issues/236"
        ledger.check_gap("A", entry)
        entry["gapType"] = "automation"
        with self.assertRaisesRegex(ValueError, "unexpected specification issue"):
            ledger.check_gap("A", entry)

    def test_variant_crosswalk_requires_an_explicit_disposition_for_every_old_trial(self):
        previous = catalog.json.dumps({"cases": self.entries}).encode()
        old, new = b"old manifest", b"new manifest"
        mapping = {"Read(True)": "Read(1)"}
        transition = {"fromSources": catalog.digest(old), "toSources": catalog.digest(new),
                      "fromEvidence": catalog.digest(previous), "revised": ["A"], "introduced": [],
                      "variantReplacements": {"A": {"Example.Fixture.Read": mapping}}, "retirementReasons": {}}
        changed = copy.deepcopy(self.entries)
        changed["A"]["source"] = "new"
        changed["A"]["tests"][0]["variants"] = ["Read(1)"]
        with self.assertRaisesRegex(ValueError, "incomplete variant"):
            ledger.compare_editions(previous, old, new, changed, transition)
        mapping["Read(False)"] = None
        with self.assertRaisesRegex(ValueError, "retirement reason"):
            ledger.compare_editions(previous, old, new, changed, transition)
        transition["retirementReasons"]["Example.Fixture.Read"] = "This edition defines only positive indexes."
        ledger.compare_editions(previous, old, new, changed, transition)
        mapping["Read(False)"] = "Read(2)"
        with self.assertRaisesRegex(ValueError, "lost a mapped"):
            ledger.compare_editions(previous, old, new, changed, transition)
        mapping["Read(False)"] = []
        with self.assertRaisesRegex(ValueError, "invalid replacement"):
            ledger.compare_editions(previous, old, new, changed, transition)

    def test_newly_parameterized_case_requires_every_replacement(self):
        del self.entries["A"]["tests"][0]["variants"]
        previous = catalog.json.dumps({"cases": self.entries}).encode()
        old, new = b"old manifest", b"new manifest"
        transition = {"fromSources": catalog.digest(old), "toSources": catalog.digest(new),
                      "fromEvidence": catalog.digest(previous), "revised": ["A"], "introduced": [],
                      "variantReplacements": {"A": {"Example.Fixture.Read": {"": ["Read(1)", "Read(2)"]}}}}
        changed = copy.deepcopy(self.entries)
        changed["A"]["source"] = "new"
        changed["A"]["tests"][0]["variants"] = ["Read(1)", "Read(2)"]
        ledger.compare_editions(previous, old, new, changed, transition)
        changed["A"]["tests"][0]["variants"].pop()
        with self.assertRaisesRegex(ValueError, "lost a mapped"):
            ledger.compare_editions(previous, old, new, changed, transition)

    def test_fixture_parameters_are_part_of_each_required_execution(self):
        test = self.entries["A"]["tests"][0]
        test["fixtures"] = ["Example.Fixture(True)", "Example.Fixture(False)"]
        self.assertEqual(len(set(ledger.test_keys(test))), 4)
        changed = copy.deepcopy(self.entries)
        changed["A"]["tests"][0]["fixtures"].pop()
        with self.assertRaisesRegex(ValueError, "lost a mapped"):
            ledger.compare(self.entries, changed)
        test["fixtures"][1] = "Example.Other(False)"
        with self.assertRaisesRegex(ValueError, "fixture variants"):
            ledger.test_keys(test)

    def test_only_an_explicit_platform_restriction_can_omit_linux(self):
        self.entries["A"]["tests"][0]["lanes"] = ["windows-net11.0", "windows-net48"]
        for source in ('[Test]\n[Platform("Win")]\npublic void Read()',
                       '[Platform("Win")]\npublic class Fixture\n{\n[Test]\npublic void Read()'):
            with patch.object(ledger, "test_location", return_value=(len(source.splitlines()), "test")), \
                    patch.object(ledger, "source_text", return_value=source):
                self.assertEqual(set(ledger.validate(self.cases, self.entries)), {"windows-net11.0", "windows-net48"})

    def test_supporting_evidence_is_required_to_run_but_cannot_close_a_case(self):
        with patch.object(ledger, "test_location", return_value=(1, "test")):
            row = self.entries["A"]
            row["tests"][0]["observations"] = []
            with self.assertRaisesRegex(ValueError, "unexpected observation"):
                ledger.validate(self.cases, self.entries)
            row.update(status="partial", gap="Missing the second read and the control.")
            self.assertEqual(len(ledger.validate(self.cases, self.entries)["linux-net11.0"]), 2)
            with self.assertRaisesRegex(ValueError, "lost a mapped"):
                ledger.compare(self.entries, {"A": dict(row, tests=[], status="missing")})

    def test_stack_transition_requires_the_exact_child_evidence_and_its_extra_trials(self):
        previous = catalog.json.dumps({"cases": self.entries}).encode()
        child = copy.deepcopy(self.entries)
        child["A"]["tests"][0]["variants"].append("Read(2)")
        child_data = catalog.json.dumps({"cases": child}).encode()
        base = "a" * 40
        transition = {"fromSources": catalog.digest(b"old"), "toSources": catalog.digest(b"new"),
                      "fromEvidence": catalog.digest(previous), "stackEvidence": {base: catalog.digest(child_data)},
                      "revised": [], "introduced": []}
        ledger.compare_editions(child_data, b"old", b"new", child, transition, base)
        with self.assertRaisesRegex(ValueError, "baseline review"):
            ledger.compare_editions(previous, b"old", b"new", child, transition, base)
        with self.assertRaisesRegex(ValueError, "baseline review"):
            ledger.compare_editions(child_data, b"old", b"new", child, transition, "b" * 40)
        with self.assertRaisesRegex(ValueError, "lost a mapped"):
            ledger.compare_editions(child_data, b"old", b"new", self.entries, transition, base)

    def test_missing_model_requires_the_exact_owner_blob_not_a_matching_filename(self):
        manifest = {"models": {"other/Model.xml": "a" * 40}, "sources": {"Binding": {}},
                    "requiredArtifacts": {"Binding": {"model/Model.xml": "b" * 40}}}
        self.assertEqual(ledger.pending_models(manifest), ["Binding: model/Model.xml"])
        manifest["models"]["sdk/Model.xml"] = "b" * 40
        self.assertEqual(ledger.pending_models(manifest), [])
        manifest["sources"].clear()
        with self.assertRaisesRegex(ValueError, "artifact owner"):
            ledger.pending_models(manifest)

    def test_checkpoint_uses_its_own_reviewed_ids_and_the_same_target_manifest(self):
        previous = catalog.json.dumps({"cases": self.entries}).encode()
        old, checkpoint, new = b"old", b"checkpoint", b"target"
        pins = catalog.digest(checkpoint)
        change = {"fromSources": pins, "fromEvidence": catalog.digest(previous),
                  "revised": ["A"], "introduced": []}
        transition = {"fromSources": catalog.digest(old), "toSources": catalog.digest(new),
                      "fromEvidence": catalog.digest(previous), "revised": [], "introduced": [],
                      "checkpoints": {pins: change}}
        current = copy.deepcopy(self.entries)
        current["A"]["source"] = "revised"
        ledger.compare_editions(previous, checkpoint, new, current, transition)
        with self.assertRaisesRegex(ValueError, "Unreviewed"):
            ledger.compare_editions(previous, old, new, current, transition)
        with self.assertRaisesRegex(ValueError, "baseline review"):
            ledger.compare_editions(previous, checkpoint, b"other", current, transition)
        with self.assertRaisesRegex(ValueError, "baseline review"):
            ledger.compare_editions(previous + b" ", checkpoint, new, current, transition)

    def test_strict_requires_complete_implementation_and_fresh_results(self):
        ledger.accept(self.entries, 2)
        with self.assertRaisesRegex(ValueError, "unaligned model"):
            ledger.accept(self.entries, 2, ["model.xml"])
        with self.assertRaisesRegex(ValueError, "execution evidence"):
            ledger.accept(self.entries, 0)
        for state in ("unreviewed", "partial", "missing", "blocked"):
            with self.subTest(state=state), self.assertRaisesRegex(ValueError, "1 open"):
                ledger.accept({**self.entries, "B": {"status": state}}, 2)

    def test_unmapped_shard_still_requires_a_unique_current_receipt(self):
        lane = "linux-net11.0"
        shards = [lane + "-01-all", lane + "-02-all", "macos-net11.0-01-all"]
        key = ("opc.ua.types.tests", "Example.Fixture", "Read(True)")
        expected = {lane: {key}}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "Other.Tests"
            path.mkdir()
            (path / "other.trx").write_text("<TestRun/>", encoding="utf-8")
            empty = ledger.receipt(Path(directory), lane, "sha", "run.1", expected, shards[1])
        self.assertEqual(empty["tests"], [])
        mapped = dict(empty, shard=shards[0], tests=[[*key, "Passed"]])
        self.assertEqual(ledger.reconcile([mapped, empty], expected, "sha", "run.1", shards), 1)
        for invalid in ([], [empty, empty], [dict(empty, shard=shards[2])], [dict(empty, run="run.2")],
                        [dict(empty, shard=None)], [dict(empty, tests=[[*key[:2], "Read(False)", "Passed"]])]):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                ledger.reconcile([mapped, *invalid], expected, "sha", "run.1", shards)

    def test_local_reconciliation_cannot_substitute_for_other_lanes(self):
        key = ("opc.ua.types.tests", "Example.Fixture", "Read(True)")
        expected = {"linux-net11.0": {key}, "windows-net11.0": {key}}
        receipt = {"revision": "head", "run": "local", "lane": "linux-net11.0", "tests": [[*key, "Passed"]]}
        self.assertEqual(ledger.reconcile([receipt], expected, "head", "local", only_lane="linux-net11.0"), 1)
        with self.assertRaisesRegex(ValueError, "missing"):
            ledger.reconcile([receipt], expected, "head", "local")
        with self.assertRaisesRegex(ValueError, "one nonempty"):
            ledger.reconcile([receipt], expected, "head", "local", only_lane="windows-net11.0")
        with self.assertRaisesRegex(ValueError, "missing"):
            ledger.reconcile([dict(receipt, tests=[])], expected, "head", "local", only_lane="linux-net11.0")

    def test_ambiguous_trx_display_cannot_satisfy_a_parameterized_case(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "example.trx"
            path.write_text("""<TestRun>
                <Results><UnitTestResult testName="Read(False)" outcome="Passed" testId="a"/></Results>
                <TestDefinitions><UnitTest id="a"><TestMethod className="Example.Fixture"
                    name="Read(True)" codeBase="Opc.Ua.Types.Tests.dll"/></UnitTest></TestDefinitions>
                </TestRun>""", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "ambiguous variant"):
                list(ledger.trx_results(path, set(ledger.test_keys(self.entries["A"]["tests"][0]))))

    def test_only_exact_current_passing_results_from_all_shards_count(self):
        test = self.entries["A"]["tests"][0]
        lane = test["lanes"][0]
        expected = {lane: set(ledger.test_keys(test))}
        receipts = []
        for variant in test["variants"]:
            with tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / "example.trx"
                path.write_text(f"""<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                    <Results><UnitTestResult testName="{variant}" outcome="Passed" testId="a"/></Results>
                    <TestDefinitions><UnitTest id="a"><TestMethod className="Example.Fixture"
                      name="{variant}" codeBase="C:\\build\\Opc.Ua.Types.Tests.dll"/></UnitTest></TestDefinitions>
                    </TestRun>""", encoding="utf-8")
                receipts.append(ledger.receipt(path.parent, lane, "head", "run", expected))
        self.assertEqual(ledger.reconcile(receipts, expected, "head", "run"), 2)
        verified = copy.deepcopy(self.entries)
        verified["A"]["tests"][0]["lanes"] = [lane]
        verified["B"] = dict(verified["A"], status="partial", gap="Requires a subscriber.")
        verified["C"] = {"status": "blocked", "owner": "Fixture", "gap": "Requires a device."}
        report = ledger.execution_report(verified, receipts, "head", "run")
        self.assertEqual(list(report["implemented"]), ["A"])
        self.assertEqual([row["name"] for row in report["implemented"]["A"]], test["variants"])
        self.assertEqual(report["open"]["B"]["supporting"], report["implemented"]["A"])
        self.assertEqual(report["open"]["C"]["supporting"], [])
        self.assertEqual(report["open"]["C"]["gap"], "Requires a device.")
        for invalid in ([], receipts[:1], receipts * 2):
            with self.assertRaisesRegex(ValueError, "missing|duplicate"):
                ledger.reconcile(invalid, expected, "head", "run")
        for field in ("run", "revision", "lane"):
            with self.subTest(field=field), self.assertRaises(ValueError):
                ledger.reconcile([dict(receipts[0], **{field: "other"}), receipts[1]], expected, "head", "run")
        for outcome in ("Failed", "NotExecuted", "Inconclusive", None):
            with self.subTest(outcome=outcome), self.assertRaises(ValueError):
                receipts[1]["tests"][0][-1] = outcome
                ledger.reconcile(receipts, expected, "head", "run")
