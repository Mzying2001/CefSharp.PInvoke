import unittest

from behavior_coverage import ASSERTIONS, PROFILE, TOKENS, classify, read
from runtime_findings import check


class EvidenceTests(unittest.TestCase):
    def test_remove_assertion(self):
        self.assertEqual(17, len(TOKENS))
        for token, assertion in TOKENS.items():
            row = dict(interface="CefSharp.IValue", asset="ref/CefSharp.dll", token=token)
            with self.subTest(token=token), self.assertRaisesRegex(ValueError, "Missing"):
                classify(row, "WPF", set(ASSERTIONS) - {assertion}, set(), {})

    def test_unregistered_or_stale(self):
        expected = read(PROFILE / "runtime-method-gaps.json")
        for key in ("direct", "unmatched"):
            for change in (expected[key][1:], [*expected[key], "unknown gap"]):
                with self.subTest(key=key), self.assertRaises(ValueError):
                    check({**expected, key: change}, expected)

    def test_incomplete_property(self):
        row = dict(interface="CefSharp.IValue", asset="ref/CefSharp.dll", token="0x17000113",
                   accessors=["getter", "setter"])
        with self.assertRaisesRegex(ValueError, "accessor"):
            classify(row, "WPF", set(ASSERTIONS), set(), {})

    def test_unverified_is_not_inapplicable(self):
        row = dict(interface="CefSharp.IFrame", name="CefSharp.IFrame::Undo", asset="ref/CefSharp.dll",
                   token="0x06000242", cases=[])
        self.assertEqual("missing", classify(row, "WinForms", [], {row["token"]}, {})[0])
        self.assertEqual("pending", classify(row, "WinForms", [], set(), {})[0])


if __name__ == "__main__":
    unittest.main()
