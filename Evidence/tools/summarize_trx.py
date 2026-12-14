"""Summarises .NET TRX files (counts per test assembly) into a CSV. Usage: python summarize_trx.py <TestResults dir> <out.csv>"""
import csv, glob, ntpath, sys, xml.etree.ElementTree as ET
ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
rows = []
for f in sorted(glob.glob(sys.argv[1] + "/*.trx")):
    r = ET.parse(f).getroot()
    c = r.find(".//t:ResultSummary/t:Counters", ns).attrib
    t = r.find("t:Times", ns).attrib
    asm = ntpath.basename(r.find(".//t:UnitTest/t:TestMethod", ns).attrib["codeBase"])
    rows.append({"assembly": asm, "trx": ntpath.basename(f), "outcome": r.find(".//t:ResultSummary", ns).attrib["outcome"],
                 **{k: int(c[k]) for k in ("total", "executed", "passed", "failed", "notExecuted")}, "start": t["start"], "finish": t["finish"]})
rows.append({"assembly": "TOTAL", **{k: sum(x[k] for x in rows) for k in ("total", "executed", "passed", "failed", "notExecuted")}})
with open(sys.argv[2], "w", newline="", encoding="utf-8") as fh:
    w = csv.DictWriter(fh, fieldnames=list(rows[0])); w.writeheader(); w.writerows(rows)
for x in rows: print(x)
