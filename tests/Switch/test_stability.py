import unittest

from host_verification import verify_stability


class StabilityEvidence(unittest.TestCase):
    def setUp(self):
        self.cycles = dict(samples=[{}] * 100, finalRoots=0, ownerThread=1, shutdownThread=1,
                           shutdownTimeout="timeout probe")
        names = ["repeated"] + [f"cold-{n:02}" for n in range(1, 21)]
        self.cases = [dict(name=name, outcome="Passed", browserExitCode=0, forcedCleanup=False) for name in names]
        self.cases[0]["cycles"] = self.cycles
        self.report = dict(rid="win-x64", commit="abc", cases=self.cases)

    def verify(self):
        return verify_stability(self.report, "win-x64", "abc")

    def test_complete(self):
        self.assertEqual(self.verify(), {"coldStarts": 20, "cycles": 100})

    def test_sandbox_contracts(self):
        self.cases.append(dict(self.cases[-1], name="custom-scheme"))
        self.assertRaises(ValueError, self.verify)
        self.cases.append(dict(self.cases[-1], name="script-lifecycle"))
        self.assertEqual(self.verify(), {"coldStarts": 20, "cycles": 100})
        self.cases[-1]["forcedCleanup"] = True
        self.assertRaises(ValueError, self.verify)

    def test_duplicate_start(self):
        self.cases[-1] = self.cases[-2]
        self.assertRaises(ValueError, self.verify)

    def test_short_run(self):
        self.cycles["samples"].pop()
        self.assertRaises(ValueError, self.verify)

    def test_unclean_exit(self):
        self.cases[-1]["forcedCleanup"] = True
        self.assertRaises(ValueError, self.verify)

    def test_wrong_commit(self):
        self.report["commit"] = "def"
        self.assertRaises(ValueError, self.verify)


if __name__ == "__main__":
    unittest.main()
