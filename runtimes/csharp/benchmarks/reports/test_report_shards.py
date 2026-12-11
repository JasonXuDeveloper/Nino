from collections import defaultdict
from fnmatch import fnmatchcase
import json
from pathlib import Path
import subprocess
import unittest

HERE = Path(__file__).parent


def plan(shards):
    result = subprocess.run(
        ["jq", "-cf", str(HERE / "report_shards.jq")],
        input=json.dumps(shards), text=True, capture_output=True, check=True,
    )
    return json.loads(result.stdout)


class ReportShardsTest(unittest.TestCase):
    def test_v3_selection_matches_shard_fixture(self):
        # Snapshot from the v3 binary's --list flat with the expected shard assignments.
        # Include unselected methods so the regression also catches widening.
        expected = defaultdict(set)
        fixture = HERE / "fixtures/v3-report-methods.txt"
        for line in fixture.read_text().splitlines():
            if line.startswith("#"):
                continue
            shard, cls, methods = line.split("\t")
            expected[shard].update(f"Nino.Benchmark.{cls}.{method}" for method in methods.split())

        names = set().union(*expected.values())
        shards = json.loads((HERE.parent / "shards.json").read_text())
        rows = plan(shards)
        self.assertEqual({row["shard"] for row in rows if "v3" in row}, expected.keys() - {"-"})
        for row in rows:
            if row["arch"] != "x64":
                self.assertNotIn("v3", row)
                continue
            with self.subTest(shard=row["shard"]):
                selected = {name for name in names if any(fnmatchcase(name, glob) for glob in row.get("v3", []))}
                self.assertEqual(selected, expected[row["shard"]])

    def test_method_globs_expand_only_the_v3_libraries(self):
        filters = ["*.Example.*Things", "*.Example.NinoSerialize*", "*.Example.MemoryPackDeserialize*",
                   "*.Example.LuminPack*", "*.Example.Json*"]
        matrix = plan({"report": [{"id": "a", "filters": filters}, {"id": "b", "filters": ["*.Example.Json*"]}]})
        self.assertEqual(matrix[0]["filters"], filters)
        self.assertCountEqual(matrix[0]["v3"], [
            "*.Example.Nino*Things", "*.Example.MemoryPack*Things",
            "*.Example.NinoSerialize*", "*.Example.MemoryPackDeserialize*",
        ])
        self.assertTrue(all("v3" not in row for row in matrix[1:]))


if __name__ == "__main__":
    unittest.main()
