#!/usr/bin/env python3
"""#318 proof: compare proof-run.sh's files. off-a vs off-b says what two on-demand runs already differ in; off-a vs on
is the claim (engines started ahead change nothing). Usage: proof-compare.py <out-dir>"""
import json, os, statistics, sys
d = sys.argv[1]
def load(name):
    p = os.path.join(d, name + ".jsonl")
    return [json.loads(l) for l in open(p)] if os.path.exists(p) else []
key = lambda r: (r["file"], r["engine"])
a, b, on = ({key(r): r for r in load(n)} for n in ("off-a", "off-b", "on"))
def same(x, y):
    return (x["error"] is None) == (y["error"] is None) and (x["hash"] == y["hash"] if x["error"] is None else True)
rows = []
for k, x in a.items():
    if k not in on or k not in b: continue
    y, z = b[k], on[k]
    rows.append({"file": k[0], "engine": k[1], "pdf": x["error"] is None, "fits": z["fits"],
                 "baseline_same": same(x, y), "on_same": same(x, z), "served": z["served"], "missed": z["missed"],
                 "failed": z["failed"], "off": x["seconds"], "on": z["seconds"]})
def group(f):
    return [r for r in rows if f(r)]
print(f"files×engines compared: {len(rows)}  (with a PDF: {sum(r['pdf'] for r in rows)})")
for eng in sorted({r['engine'] for r in rows}):
    g = group(lambda r: r["engine"] == eng)
    pdf = [r for r in g if r["pdf"]]
    served = [r for r in pdf if r["served"] > 0]
    line = (f"  {eng}: {len(g)} runs, {len(pdf)} with a PDF; baseline same {sum(r['baseline_same'] for r in g)}/{len(g)}; "
            f"on same as off {sum(r['on_same'] for r in g)}/{len(g)}; served ahead {len(served)}; "
            f"failed {sum(r['failed'] for r in g)}")
    if served:
        line += (f"; median on {statistics.median(r['on'] for r in served):.3f} s vs off "
                 f"{statistics.median(r['off'] for r in served):.3f} s")
    print(line)
bad = [r for r in rows if not r["on_same"]]
nobase = [r for r in rows if not r["baseline_same"]]
print(f"on differs from off: {len(bad)} (of which the baseline differs too: {sum(not r['baseline_same'] for r in bad)})")
for r in bad[:20]:
    print("   ", r["engine"], r["file"], "baseline_same" if r["baseline_same"] else "baseline differs too")
print(f"baseline differs (two on-demand runs): {len(nobase)}")
for r in nobase[:10]:
    print("   ", r["engine"], r["file"])
for name in ("at-once-on", "at-once-off"):
    for r in load(name):
        print(f"{name} n={r['n']}: wall {r['wall']} s, each {r['each']}, same as solo {r['same_as_solo']}/{r['n']}, "
              f"served {r['served']}, missed {r['missed']}, failed {r['failed']}, waiting before {r['waiting_before']}"
              + (f", errors {r['errors']}" if r['errors'] else ""))
for r in load("xelatex"):
    print(f"xelatex {os.path.basename(os.path.dirname(r['file']))}/{os.path.basename(r['file'])}: served {r['served']}, "
          f"exit {r['cold_exit']}/{r['warm_exit']}, same {r['cold_hash'] == r['warm_hash'] and r['cold_hash'] != ''}, "
          f"{r['cold_seconds']} s → {r['warm_seconds']} s")
with open(os.path.join(d, "compare.json"), "w") as f:
    json.dump(rows, f, indent=0)
