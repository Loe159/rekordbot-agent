import unittest
from tools.verify_agent_foundation import validate

def phase(pid, deps=(), status="pending", evidence=()):
    return {"id": pid, "title": pid, "depends_on": list(deps), "status": status, "evidence": list(evidence)}

def check(*phases):
    return validate({"schema_version": 1, "phases": list(phases)})

class RoadmapTest(unittest.TestCase):
    def test_valid(self):
        self.assertEqual(check(phase("P0", status="ready"), phase("P1", ["P0"])), [])
    def test_done_without_evidence(self):
        self.assertTrue(any("without evidence" in e for e in check(phase("P0", status="done"))))
    def test_unknown_dependency(self):
        self.assertTrue(any("unknown dependency" in e for e in check(phase("P0", ["missing"]))))
    def test_cycle(self):
        self.assertTrue(any("cycle" in e for e in check(phase("P0", ["P1"]), phase("P1", ["P0"]))))
    def test_ready_depends_on_done(self):
        self.assertTrue(any("not done" in e for e in check(phase("P0"), phase("P1", ["P0"], "ready"))))
    def test_duplicate_id(self):
        self.assertTrue(any("duplicate phase" in e for e in check(phase("P0"), phase("P0"))))
    def test_done_with_evidence(self):
        self.assertEqual(check(phase("P0", status="done", evidence=["test log"]), phase("P1", ["P0"], "ready")), [])
    def test_malformed_status(self):
        p = phase("P0")
        p["status"] = []
        self.assertTrue(any("invalid status" in e for e in check(p)))

if __name__ == "__main__":
    unittest.main()
