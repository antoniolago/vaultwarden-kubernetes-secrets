#!/usr/bin/env python3
"""Logic tests for the compatibility matrix: no container, no browser, no cluster.

Run with `python3 test_matrix.py` (stdlib only).
"""

import json
import tempfile
import unittest
from pathlib import Path

import run_matrix as rm


def cell(vw, vks, ok=True, pad=0):
    return {"version": vw, "vks_version": vks, "vks_image": rm.vks_image_ref(vks),
            "webvault": "2026.7.0", "has_item_key": not ok, "ok": ok, "pad_errors": pad,
            "secrets_detected": 0 if not ok else 1, "item_name_decoded": ok,
            "reconciled": ok, "vks_returncode": 0, "duration_s": 12.0,
            "tested_at": "2026-12-03T10:00:00-0300"}


class StateMigrationTest(unittest.TestCase):
    def test_v1_state_is_rekeyed_by_image(self):
        v1 = {"tested": {"1.37.4": dict(cell("1.37.4", "2.1.0")), 
                         "1.37.5": {"version": "1.37.5", "ok": False, "pad_errors": 7,
                                    "vks_image": "ghcr.io/x/y:pr-28-bd7b7ac6"}},
              "errors": {"1.37.0": {"version": "1.37.0", "error": "boom",
                                    "vks_image": "ghcr.io/x/y:pr-28-bd7b7ac6"}}}
        state = rm.migrate_state(v1)
        self.assertEqual(state["schema"], rm.SCHEMA)
        self.assertNotIn("tested", state)
        self.assertIn("1.37.4|2.1.0", state["cells"])
        self.assertIn("1.37.5|pr-28-bd7b7ac6", state["cells"])
        self.assertIn("1.37.0|pr-28-bd7b7ac6", state["errors"])
        # Idempotent: migrating twice changes nothing.
        self.assertEqual(state, rm.migrate_state(json.loads(json.dumps(state))))

    def test_cell_key_separates_vaultwarden_from_vks(self):
        self.assertEqual(rm.cell_key("1.37.5", "2.2.1"), "1.37.5|2.2.1")


class RecommendationTest(unittest.TestCase):
    def setUp(self):
        self.state = rm.migrate_state({"schema": rm.SCHEMA, "cells": {}, "errors": {}})
        for vw, vks, ok in [("1.37.5", "2.2.1", True), ("1.37.4", "2.2.1", True),
                            ("1.37.3", "2.2.1", False), ("1.37.3", "2.1.0", True)]:
            self.state["cells"][rm.cell_key(vw, vks)] = cell(vw, vks, ok=ok)
        self.columns = ["2.2.1", "2.1.0"]

    def test_newest_passing_release_is_recommended(self):
        self.assertEqual(rm.recommended_vks(self.state, "1.37.5", self.columns), "2.2.1")

    def test_older_release_is_recommended_when_the_newest_breaks(self):
        self.assertEqual(rm.recommended_vks(self.state, "1.37.3", self.columns), "2.1.0")

    def test_untested_version_has_no_recommendation(self):
        self.assertIsNone(rm.recommended_vks(self.state, "1.37.2", self.columns))


class MapTargetsTest(unittest.TestCase):
    def test_only_versions_that_fail_the_newest_release_are_mapped_back(self):
        state = rm.migrate_state({"schema": rm.SCHEMA, "cells": {}, "errors": {}})
        state["cells"][rm.cell_key("1.37.5", "2.2.1")] = cell("1.37.5", "2.2.1", ok=True)
        state["cells"][rm.cell_key("1.37.4", "2.2.1")] = cell("1.37.4", "2.2.1", ok=False, pad=7)
        state["cells"][rm.cell_key("1.37.3", "2.1.0")] = cell("1.37.3", "2.1.0", ok=True)
        self.assertEqual(rm.map_targets(state, "2.2.1"), ["1.37.4"])
        self.assertEqual(rm.map_targets(state, "2.1.0"), [])


class ReportTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        root = Path(self.tmp.name)
        self._saved = (rm.STATE, rm.REPORT, rm.WORK)
        rm.STATE = root / "state.json"
        rm.REPORT = root / "report.html"
        rm.WORK = root / "work"
        rm.WORK.mkdir()

    def tearDown(self):
        rm.STATE, rm.REPORT, rm.WORK = self._saved

    def test_matrix_has_one_column_per_release_and_a_recommendation(self):
        state = rm.migrate_state({"schema": rm.SCHEMA, "cells": {}, "errors": {}})
        state["cells"][rm.cell_key("1.37.5", "2.2.1")] = cell("1.37.5", "2.2.1", ok=True)
        state["cells"][rm.cell_key("1.37.3", "2.2.1")] = cell("1.37.3", "2.2.1", ok=False, pad=7)
        state["cells"][rm.cell_key("1.37.3", "2.1.0")] = cell("1.37.3", "2.1.0", ok=True)
        # A test image must not become a column (it is not a release).
        state["cells"][rm.cell_key("1.37.2", "pr-28-bd7b7ac6")] = {
            "version": "1.37.2", "ok": True, "pad_errors": 0, "secrets_detected": 1,
            "item_name_decoded": True, "has_item_key": False,
            "vks_image": "ghcr.io/x/y:pr-28-bd7b7ac6", "tested_at": "2026-11-09T11:00:00-0300"}

        rm.write_report(state, [], gate=("1.37.5", "2.2.1"))
        html = rm.REPORT.read_text()

        self.assertIn("<th>VKS 2.2.1</th>", html)
        self.assertIn("<th>VKS 2.1.0</th>", html)
        self.assertNotIn("pr-28-bd7b7ac6</th>", html)
        self.assertIn("Gate:", html)
        self.assertIn("2.1.0</td>", html)  # 1.37.3 falls back to 2.1.0
        self.assertIn("(atual)", html)     # 1.37.5 rides the newest release



class ImageVersionTest(unittest.TestCase):
    def test_release_reference_keeps_the_tag(self):
        self.assertEqual(rm.image_version(rm.vks_image_ref("2.2.1")), "2.2.1")

    def test_pinned_image_is_kept_apart_from_release_cells(self):
        pinned = rm.image_version("localhost/vks:2.2.1")
        release = rm.image_version(rm.vks_image_ref("2.2.1"))
        self.assertEqual(pinned, "pin-2.2.1")
        self.assertNotEqual(pinned, release)


if __name__ == "__main__":
    unittest.main(verbosity=2)
