"""
Merges the Coverlet Cobertura files of all .NET test projects (one per test project) into per-assembly / per-layer coverage.
A source line counts as covered if ANY test project executed it; for branches, the best covered/total per line is kept.
Reports with and without EF Core generated migration code (src/Infrastructure/Persistence/Migrations), which is generated,
not hand-written. No external report tool is needed (ReportGenerator is not installed and was not downloaded).

    ml/.venv/Scripts/python Evidence/tools/summarize_coverage.py
"""
from __future__ import annotations

import glob
import html
import json
import re
import xml.etree.ElementTree as ET
from collections import defaultdict
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
OUT = REPO / "Evidence" / "verification" / "code_coverage"
LAYER = {"PricePred.Domain": "Domain", "PricePred.Application": "Application", "PricePred.Infrastructure": "Infrastructure",
         "PricePred.Web": "Web"}


def main() -> None:
    files = sorted(glob.glob(str(OUT / "TestResults" / "*" / "coverage.cobertura.xml")))
    lines: dict[tuple[str, str, int], int] = {}                 # (assembly, file, line) -> hits (max)
    branches: dict[tuple[str, str, int], tuple[int, int]] = {}  # -> (covered, total) best
    for f in files:
        root = ET.parse(f).getroot()
        sources = [s.text or "" for s in root.iter("source")]
        for pkg in root.iter("package"):
            asm = pkg.get("name")
            for cls in pkg.iter("class"):
                # filenames are relative to one of this report's <source> roots, and the roots differ between reports:
                # key on the resolved path relative to the repository so the same file merges across reports
                fn = cls.get("filename")
                for s in sources:
                    cand = Path(s) / fn
                    if cand.exists():
                        fn = str(cand.resolve().relative_to(REPO.resolve())).replace("\\", "/")
                        break
                else:
                    raise SystemExit(f"cannot resolve {fn} against {sources}")
                for ln in cls.iter("line"):
                    key = (asm, fn, int(ln.get("number")))
                    lines[key] = max(lines.get(key, 0), int(ln.get("hits")))
                    if ln.get("branch") == "True":
                        m = re.search(r"\((\d+)/(\d+)\)", ln.get("condition-coverage", ""))
                        if m:
                            c, t = int(m.group(1)), int(m.group(2))
                            old = branches.get(key, (0, t))
                            branches[key] = (max(old[0], c), max(old[1], t))

    def is_migration(fn: str) -> bool:
        return "Migrations" in fn.replace("\\", "/").split("/")

    rows = []
    for scope in ("all_code", "excluding_ef_migrations"):
        agg = defaultdict(lambda: [0, 0, 0, 0])
        for (asm, fn, _), hits in lines.items():
            if scope == "excluding_ef_migrations" and is_migration(fn):
                continue
            a = agg[asm]
            a[0] += 1
            a[1] += hits > 0
        for (asm, fn, _), (c, t) in branches.items():
            if scope == "excluding_ef_migrations" and is_migration(fn):
                continue
            agg[asm][2] += t
            agg[asm][3] += c
        tot = [0, 0, 0, 0]
        for asm in sorted(agg):
            lv, lc, bv, bc = agg[asm]
            tot = [x + y for x, y in zip(tot, agg[asm])]
            rows.append({"scope": scope, "assembly": asm, "layer": LAYER.get(asm, "other"), "lines_valid": lv, "lines_covered": lc,
                         "line_coverage_pct": round(100 * lc / lv, 2) if lv else None, "branches_valid": bv, "branches_covered": bc,
                         "branch_coverage_pct": round(100 * bc / bv, 2) if bv else None})
        rows.append({"scope": scope, "assembly": "TOTAL (src: Domain+Application+Infrastructure+Web)", "layer": "all",
                     "lines_valid": tot[0], "lines_covered": tot[1], "line_coverage_pct": round(100 * tot[1] / tot[0], 2),
                     "branches_valid": tot[2], "branches_covered": tot[3],
                     "branch_coverage_pct": round(100 * tot[3] / tot[2], 2) if tot[2] else None})
    import csv
    with (OUT / "coverage_summary.csv").open("w", newline="", encoding="utf-8") as fh:
        w = csv.DictWriter(fh, fieldnames=list(rows[0]))
        w.writeheader()
        w.writerows(rows)
    (OUT / "coverage_inputs.json").write_text(json.dumps({"cobertura_files": [str(Path(f).relative_to(REPO)) for f in files],
                                                          "merge_rule": "line covered if hits>0 in any test project; branch: best per line"},
                                                         indent=2), encoding="utf-8")
    # per-file table (merged) + minimal static HTML report
    per_file = defaultdict(lambda: [0, 0])
    for (asm, fn, _), hits in lines.items():
        per_file[(asm, fn)][0] += 1
        per_file[(asm, fn)][1] += hits > 0
    with (OUT / "coverage_by_file.csv").open("w", newline="", encoding="utf-8") as fh:
        w = csv.writer(fh)
        w.writerow(["assembly", "file", "lines_valid", "lines_covered", "line_coverage_pct", "ef_migration"])
        for (asm, fn), (lv, lc) in sorted(per_file.items()):
            w.writerow([asm, fn, lv, lc, round(100 * lc / lv, 2) if lv else "", is_migration(fn)])
    h = ["<!doctype html><meta charset='utf-8'><title>PricePred .NET code coverage</title>",
         "<style>body{font:14px system-ui;margin:2em;color:#191919}table{border-collapse:collapse;margin:1em 0}"
         "td,th{border-bottom:1px solid #e7e7e7;padding:4px 10px;text-align:right}td:first-child,th:first-child,td:nth-child(2)"
         "{text-align:left}</style>", "<h1>Покриття коду .NET (Coverlet, об'єднано з усіх тестових проєктів)</h1>",
         f"<p>Вхідні файли Cobertura: {len(files)}. Рядок вважається покритим, якщо його виконав будь-який тестовий проєкт.</p>"]
    for scope, title in (("all_code", "Увесь код"), ("excluding_ef_migrations", "Без згенерованих міграцій EF Core")):
        h.append(f"<h2>{title}</h2><table><tr><th>Збірка</th><th>Шар</th><th>Рядків</th><th>Покрито</th><th>Рядки, %</th>"
                 "<th>Гілок</th><th>Покрито</th><th>Гілки, %</th></tr>")
        for r in rows:
            if r["scope"] == scope:
                h.append("<tr>" + "".join(f"<td>{html.escape(str(r[k]))}</td>" for k in
                                          ("assembly", "layer", "lines_valid", "lines_covered", "line_coverage_pct",
                                           "branches_valid", "branches_covered", "branch_coverage_pct")) + "</tr>")
        h.append("</table>")
    h.append("<h2>За файлами (найнижче покриття першими)</h2><table><tr><th>Файл</th><th>Збірка</th><th>Рядків</th><th>%</th></tr>")
    for (asm, fn), (lv, lc) in sorted(per_file.items(), key=lambda kv: kv[1][1] / max(kv[1][0], 1)):
        h.append(f"<tr><td>{html.escape(fn)}</td><td>{asm}</td><td>{lv}</td><td>{100 * lc / max(lv, 1):.1f}</td></tr>")
    h.append("</table>")
    (OUT / "coverage_report.html").write_text("\n".join(h), encoding="utf-8")
    for r in rows:
        print(r)


if __name__ == "__main__":
    main()
