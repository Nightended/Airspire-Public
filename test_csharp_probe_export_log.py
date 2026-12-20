import tempfile
import unittest
from pathlib import Path
from csharp_probe_export_log import build_errors
from csharp_probe_export_log import LATE_EDITOR_GET, LATE_STACK, inspect_export_log

DONE = "[ DONE ] export"
LATE = f"{LATE_EDITOR_GET}\n    {LATE_STACK}"


class ExportLogTests(unittest.TestCase):
    def test_diagnostics_are_bounded_and_exclude_non_errors(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            logs = root / "editor_data/mono/build_logs"
            logs.mkdir(parents=True)
            (logs / "msbuild_log.txt").write_text(
                "warning CS0001: ignore\n" + f"{root}/Generated.cs(5,1): error CS8901: native only\n" * 2)
            (logs / "msbuild_issues.csv").write_text('error,script,1,1,CS8901,"bad, call"\nwarning,ignore\n')
            (root / "other.log").write_text("error: ignore")
            lines = list(build_errors(root))
            self.assertEqual(len(lines), 2)
            self.assertTrue(all("CS8901" in s and str(root) not in s for s in lines))
            (root / "retry.log").write_text("".join(f"error MSB1234: {i}\n" for i in range(20)))
            self.assertEqual(len(list(build_errors(root))), 12)

    def test_clean_and_warning_only(self):
        for log in (DONE, DONE + "\nWARNING: something else"):
            self.assertFalse(inspect_export_log(log))

    def test_real_late_diagnostic_and_color(self):
        self.assertTrue(inspect_export_log(DONE + "\r\n\r\n" + LATE))
        self.assertTrue(inspect_export_log("[DONE] export\n\x1b[31m" + LATE + "\x1b[0m"))

    def test_other_errors_and_ambiguous_diagnostics(self):
        bad = (
            LATE, LATE + "\n" + DONE, DONE + "\n" + LATE_EDITOR_GET,
            DONE + "\n" + LATE.replace(":1514)", ":1515)"),
            DONE + "\n" + LATE.replace("\n", "\nextra\n", 1),
            DONE + "\n" + LATE + "\n" + LATE,
            "ERROR: test\n" + DONE + "\n" + LATE,
            DONE + "\n" + LATE + "\nSCRIPT ERROR: test",
            DONE + "\n" + DONE + "\n" + LATE,
        )
        for log in bad:
            with self.subTest(log=log), self.assertRaises(ValueError):
                inspect_export_log(log)
