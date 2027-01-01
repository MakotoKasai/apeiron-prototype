import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
IDS = [f"{kind}{n:02}" for kind, count in (("P", 6), ("G", 7), ("B", 5), ("M", 4))
       for n in range(1, count + 1)]


def table_rows(path: Path) -> list[list[str]]:
    return [[cell.strip() for cell in line.strip("|").split("|")]
            for line in path.read_text(encoding="utf-8").splitlines()
            if re.match(r"\| [PGBM]\d\d \|", line)]


class DocsTest(unittest.TestCase):
    def test_every_scenario_has_all_columns(self):
        rows = [row for name in ("operations", "gates", "performance", "maintainability")
                for row in table_rows(ROOT / f"shared/scenarios/{name}.md")]
        self.assertEqual([row[0] for row in rows], IDS)
        for row in rows:
            self.assertEqual(len(row), 7, row[0])
            self.assertTrue(all(row), row[0])

    def test_reports_are_equal_and_untested(self):
        texts = []
        for name, label in (("avalonia", "Avalonia"), ("tauri", "Tauri")):
            path = ROOT / f"docs/reports/{name}.md"
            rows = table_rows(path)
            self.assertEqual([row[0] for row in rows], IDS)
            texts.append(path.read_text(encoding="utf-8").replace(label, "候補"))
        self.assertEqual(*texts)

    def test_relative_links_exist(self):
        for path in ROOT.rglob("*.md"):
            relative = path.relative_to(ROOT)
            if relative.parts[0] in ("work", "local") or "samples" in relative.parts:
                continue
            text = re.sub(r"~~~.*?~~~|`[^`\n]*`", "", path.read_text(encoding="utf-8"),
                          flags=re.DOTALL)
            for target in re.findall(r"\]\(([^)#]+)", text):
                if not target.startswith("https://"):
                    self.assertTrue((path.parent / target).exists(), f"{relative}: {target}")


if __name__ == "__main__":
    unittest.main()
