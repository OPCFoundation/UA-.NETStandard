# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

"""Native USD prerequisite for CTT-OU-DynamicComposition-05, not a connector CTT result.

Run with a Python environment containing usd-core:
    python -m unittest discover -s tests\\Opc.Ua.OpenUsd.Tests\\Native -v

Set OPCUA_OWNED_RETRACTION_EVIDENCE to a fresh directory to retain reopened
USD snapshots and native change notices. No production host opts into this fixture.
"""

import json
import os
from pathlib import Path
import tempfile
from threading import Event, Lock
import unittest

from pxr import Sdf, Tf, Usd


_FIRST = "/World/Slots/First"
_SECOND = "/World/Slots/Second"
_CONTROL = "/World/Slots/Independent"


class _ExclusiveReferenceLayer:
    """Owns one descriptor's anonymous layer and its private stage slot.

    All host edits to that slot must serialize with replacement. The before
    image detects drift, not concurrent editing by an external USD process.
    """

    def __init__(self, weaker, independent, asset):
        self._gate = Lock()
        self._sites = {"first": _FIRST, "second": _SECOND}
        self._reference = Sdf.Reference(asset.identifier, Sdf.Path("/Component"))
        self._selection = ()
        self._layer = Sdf.Layer.CreateAnonymous("owned-references.usda")
        self._root = Sdf.Layer.CreateAnonymous("private-composition.usda")
        self._independent = independent
        self._weaker = weaker
        self._root.subLayerPaths = [independent.identifier, self._layer.identifier, weaker.identifier]
        self.stage = Usd.Stage.Open(self._root)
        self._remember_publication()

    def _remember_publication(self):
        self._claim = object()
        self._before_layer = self._layer.ExportToString()
        self._before_root = self._root.ExportToString()

    @property
    def claim(self):
        return self._claim

    def replace(self, claim, selection, cancel):
        with self._gate:
            if claim is not self.claim:
                raise PermissionError("Not the current claim for this layer slot")
            if (self._root.ExportToString() != self._before_root or
                    self._layer.ExportToString() != self._before_layer):
                raise RuntimeError("Published slot or owned layer changed outside the owner")
            selected = tuple(sorted(selection))
            if len(set(selected)) != len(selected) or any(key not in self._sites for key in selected):
                raise ValueError("Selection contains a duplicate or unadmitted component")
            if selected == self._selection:
                return self.claim
            candidate = Sdf.Layer.CreateAnonymous("owned-references.usda")
            for key in selected:
                prim = Sdf.CreatePrimInLayer(candidate, self._sites[key])
                prim.referenceList.prependedItems = [self._reference]
            if cancel.is_set():
                raise InterruptedError("Cancelled before publication")

            # Nothing authored on the detached candidate can affect the live stage
            # before this single native edit of the host's private slot.
            self._root.subLayerPaths = [
                self._independent.identifier, candidate.identifier, self._weaker.identifier
            ]
            self._layer = candidate
            self._selection = selected
            self._remember_publication()
            return self.claim


def _define_int(layer, path, name, value):
    prim = Sdf.CreatePrimInLayer(layer, path)
    prim.specifier = Sdf.SpecifierDef
    attribute = Sdf.AttributeSpec(prim, name, Sdf.ValueTypeNames.Int)
    attribute.default = value
    return prim


def _observe(stage):
    def get(path, name):
        prim = stage.GetPrimAtPath(path)
        if not prim:
            return None
        attribute = prim.GetAttribute(name)
        return attribute.Get() if attribute else None

    first = stage.GetPrimAtPath(_FIRST)
    return {
        "firstActive": bool(first and first.IsActive()),
        "firstDefined": bool(first and first.IsDefined()),
        "weaker": get(_FIRST, "weaker"),
        "independentProperty": get(_FIRST, "independent"),
        "firstReference": get(_FIRST, "reference"),
        "secondReference": get(_SECOND, "reference"),
        "independentReference": get(_CONTROL, "reference"),
        "container": get("/World/Slots", "container"),
    }


class OwnedComponentRetractionTests(unittest.TestCase):
    def setUp(self):
        evidence = os.environ.get("OPCUA_OWNED_RETRACTION_EVIDENCE")
        if evidence:
            self.directory = Path(evidence).resolve() / self._testMethodName
            self.directory.mkdir(parents=True)
        else:
            temp = tempfile.TemporaryDirectory()
            self.addCleanup(temp.cleanup)
            self.directory = Path(temp.name).resolve()
        self.asset = self._layer("component")
        self.weaker = self._layer("weaker")
        self.independent = self._layer("independent")
        _define_int(self.asset, "/Component", "reference", 17)
        Sdf.CreatePrimInLayer(self.weaker, "/World").specifier = Sdf.SpecifierDef
        Sdf.CreatePrimInLayer(self.weaker, "/World/Slots").specifier = Sdf.SpecifierDef
        _define_int(self.weaker, _FIRST, "weaker", 23)
        same_prim = _define_int(self.independent, _FIRST, "independent", 37)
        same_prim.specifier = Sdf.SpecifierOver
        _define_int(self.independent, "/World/Slots", "container", 41)
        control = Sdf.CreatePrimInLayer(self.independent, _CONTROL)
        control.specifier = Sdf.SpecifierDef
        control.referenceList.prependedItems = [Sdf.Reference("component.usda", Sdf.Path("/Component"))]
        self.inputs = [self.asset, self.weaker, self.independent]
        for layer in self.inputs:
            self.assertTrue(layer.Save())
        self.before = [Path(layer.realPath).read_bytes() for layer in self.inputs]
        self.before_content = [layer.ExportToString() for layer in self.inputs]
        self.owner = _ExclusiveReferenceLayer(self.weaker, self.independent, self.asset)
        self.cancel = Event()
        self.notices = []
        self.refusals = {}

        def changed(notice, sender):
            self.notices.append({
                "resync": [str(path) for path in notice.GetResyncedPaths()],
                "stage": _observe(sender),
            })

        self._on_change = changed
        listener = Tf.Notice.Register(Usd.Notice.ObjectsChanged, self._on_change, self.owner.stage)
        self.addCleanup(listener.Revoke)

    def _layer(self, name):
        layer = Sdf.Layer.CreateNew((self.directory / f"{name}.usda").as_posix())
        self.assertTrue(layer)
        return layer

    def _live_layer(self):
        root = self.owner.stage.GetRootLayer()
        return Sdf.Layer.Find(root.subLayerPaths[1])

    def _capture(self, label, reference_paths):
        live = self._live_layer()
        operations = {}
        prim_paths = set()

        def inspect(path):
            if path == Sdf.Path.absoluteRootPath:
                self.assertEqual(live.pseudoRoot.ListInfoKeys(), [])
                return
            prim = live.GetPrimAtPath(path)
            self.assertTrue(prim, f"Unexpected owned opinion at {path}")
            prim_paths.add(str(path))
            self.assertEqual(prim.specifier, Sdf.SpecifierOver)
            self.assertFalse(prim.HasInfo("active"))
            if prim.HasInfo("references"):
                self.assertCountEqual(prim.ListInfoKeys(), ["specifier", "references"])
                expected_reference = Sdf.ReferenceListOp()
                expected_reference.prependedItems = [Sdf.Reference(self.asset.identifier, Sdf.Path("/Component"))]
                self.assertEqual(prim.GetInfo("references"), expected_reference)
                operations[str(path)] = [str(ref) for ref in prim.referenceList.prependedItems]
            else:
                self.assertEqual(prim.ListInfoKeys(), ["specifier"])

        live.Traverse(Sdf.Path.absoluteRootPath, inspect)
        self.assertEqual(set(operations), set(reference_paths))
        parents = {"/World", "/World/Slots"} if reference_paths else set()
        self.assertEqual(prim_paths, set(reference_paths) | parents)
        name = f"{label}-owned.usda"
        self.assertTrue(live.Export((self.directory / name).as_posix()))
        snapshot = self._layer(label)
        snapshot.subLayerPaths = ["independent.usda", name, "weaker.usda"]
        self.assertTrue(snapshot.Save())
        reopened = _observe(Usd.Stage.Open(snapshot))
        self.assertEqual(reopened, _observe(self.owner.stage))
        expected = {
            "firstActive": True,
            "firstDefined": True,
            "weaker": 23,
            "independentProperty": 37,
            "firstReference": 17 if _FIRST in reference_paths else None,
            "secondReference": 17 if _SECOND in reference_paths else None,
            "independentReference": 17,
            "container": 41,
        }
        self.assertEqual(reopened, expected)
        self.assertEqual([Path(layer.realPath).read_bytes() for layer in self.inputs], self.before)
        self.assertEqual([layer.ExportToString() for layer in self.inputs], self.before_content)
        return {"snapshot": f"{label}.usda", "references": operations, "stage": reopened}

    def _assert_refused(self, label, error, claim, selection):
        stage = self.owner.stage
        before = [(layer.identifier, layer.ExportToString()) for layer in stage.GetLayerStack()]
        composed = _observe(stage)
        count = len(self.notices)
        current = self.owner.claim
        with self.assertRaises(error) as caught:
            self.owner.replace(claim, selection, self.cancel)
        self.assertEqual([(layer.identifier, layer.ExportToString()) for layer in stage.GetLayerStack()], before)
        self.assertEqual(_observe(stage), composed)
        self.assertEqual(len(self.notices), count)
        self.assertIs(self.owner.claim, current)
        self.refusals[label] = {"reason": str(caught.exception), "stage": composed, "noticeCount": count}

    def _write_receipt(self, snapshots=()):
        (self.directory / "receipt.json").write_text(
            json.dumps({
                "usd": Usd.GetVersion(),
                "snapshots": snapshots,
                "notices": self.notices,
                "refusals": self.refusals,
            }, indent=2) + "\n",
            encoding="utf-8",
        )

    def test_complete_replacement_and_retraction_reveal_weaker_prim(self):
        snapshots = [self._capture("00-before", [])]
        selections = [
            ("01-add", ["first"], [_FIRST]),
            ("02-replace", ["second"], [_SECOND]),
            ("03-reselect", ["second", "first"], [_FIRST, _SECOND]),
            ("04-release-all", [], []),
        ]
        for label, selection, paths in selections:
            with self.subTest(stage=label):
                count = len(self.notices)
                current = self.owner.claim
                self.assertIsNot(self.owner.replace(current, selection, self.cancel), current)
                snapshot = self._capture(label, paths)
                snapshots.append(snapshot)
                self.assertEqual(len(self.notices), count + 1)
                self.assertEqual(self.notices[-1]["stage"], snapshot["stage"])
        current = self.owner.claim
        self.assertIs(self.owner.replace(current, [], self.cancel), current)
        self.assertEqual(len(self.notices), len(selections))
        self._write_receipt(snapshots)

    def test_foreign_stale_invalid_and_cancelled_replacements_do_not_publish(self):
        foreign = _ExclusiveReferenceLayer(self.weaker, self.independent, self.asset)
        stale = self.owner.claim
        empty = self._live_layer().ExportToString()
        first = self.owner.replace(stale, ["first"], self.cancel)
        current = self.owner.replace(first, [], self.cancel)
        self.assertEqual(self._live_layer().ExportToString(), empty)
        self._assert_refused("stale-even-after-identical-content", PermissionError, stale, ["first"])
        current = self.owner.replace(current, ["first"], self.cancel)
        self._assert_refused("foreign-claim", PermissionError, foreign.claim, [])
        self._assert_refused("duplicate", ValueError, current, ["second", "second"])
        self._assert_refused("unadmitted", ValueError, current, ["second", "unadmitted"])
        self.cancel.set()
        self._assert_refused("cancelled", InterruptedError, current, ["second"])
        self._write_receipt([self._capture("refused", [_FIRST])])

    def test_same_prim_foreign_opinion_invalidates_before_image(self):
        current = self.owner.replace(self.owner.claim, ["first"], self.cancel)
        live = self._live_layer()
        foreign = Sdf.AttributeSpec(live.GetPrimAtPath(_FIRST), "foreign", Sdf.ValueTypeNames.Int)
        foreign.default = 59
        self._assert_refused("foreign-opinion", RuntimeError, current, [])
        self.assertEqual(self.owner.stage.GetPrimAtPath(_FIRST).GetAttribute("foreign").Get(), 59)
        self._write_receipt()

    def test_equal_content_layer_in_replaced_slot_does_not_transfer_authority(self):
        current = self.owner.replace(self.owner.claim, ["first"], self.cancel)
        root = self.owner.stage.GetRootLayer()
        live = self._live_layer()
        foreign = Sdf.Layer.CreateAnonymous("substituted.usda")
        self.assertTrue(foreign.ImportFromString(live.ExportToString()))
        self.assertEqual(foreign.ExportToString(), live.ExportToString())
        root.subLayerPaths = [self.independent.identifier, foreign.identifier, self.weaker.identifier]
        self._assert_refused("substituted-slot", RuntimeError, current, [])
        self.assertEqual(self.owner.stage.GetPrimAtPath(_FIRST).GetAttribute("reference").Get(), 17)
        self._write_receipt()
