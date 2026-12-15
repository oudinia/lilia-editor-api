#!/usr/bin/env python3
"""The E2 checkpoint table from e2c.py runs: ck-summary.py ck-*.jsonl > table.md

Per case and engine: cold median, checkpoint median, change against cold, identical PDFs (timed run and the untimed
re-lay), second passes, edit position, checkpoint processes and their PSS. Edits that reflow (pdftotext's line count
changed) get their own row, as asked. Then, for documents with a second pass, the split between the two passes; and
for long documents, time against edit position."""
import json, statistics, sys


def load(p):
    head, rows, summ = None, [], None
    for l in open(p):
        if l.startswith("SUMMARY "):
            summ = json.loads(l[8:])
        elif l.startswith("{"):
            d = json.loads(l)
            if "main_line" in d:
                head = d
            else:
                rows.append(d)
    return head, rows, summ


def med(xs):
    xs = [x for x in xs if x is not None]
    return statistics.median(xs) if xs else None


def pct(a, b):
    return f"{(a / b - 1) * 100:+.0f}%" if a is not None and b else "–"


def s(x):
    return f"{x:.3f} s" if x is not None else "–"


runs = []
for p in sys.argv[1:]:
    head, rows, summ = load(p)
    if summ and rows:
        runs.append((p, head, rows, summ))

print("| Case | Engine | Edits | Cold (median) | Checkpoint (median) | vs cold | Re-lay after it (median) | "
      "Identical PDFs (timed / re-lay) | 2nd pass | Edit position (median) | Checkpoints | PSS (max) |")
print("|---|---|---|---|---|---|---|---|---|---|---|---|")
for p, head, rows, summ in runs:
    lay = "" if summ.get("lay") in (None, "background") else f" ({summ['lay']} laying)"
    if summ.get("spread", 32) != 32:
        lay += f", {summ['spread']} checkpoints"
    for label, sub in (("", [r for r in rows if not r.get("reflow")]), ("reflow", [r for r in rows if r.get("reflow")])):
        if not sub:
            continue
        c, k = med(r["cold"] for r in sub), med(r["ck"] for r in sub)
        ident = sum(r["identical"] for r in sub)
        bg = sum(bool(r.get("bg_identical")) for r in sub) if summ.get("lay") != "inline" else None
        name = summ["case"] + (" (edits that reflow)" if label else "")
        print(f"| {name} | {summ['engine']}{lay} | {len(sub)} | {s(c)} | {s(k)} | **{pct(k, c)}** | "
              f"{s(med(r.get('bg') for r in sub))} | "
              f"{ident}/{len(sub)}" + (f" / {bg}/{len(sub)}" if bg is not None else "") + " | "
              f"{sum(r['ck_passes'] > 1 for r in sub)} | {med(r['pos'] for r in sub) * 100:.0f}% | "
              f"{max(r['checkpoints'] for r in sub)} | {max(r['pss_mb'] for r in sub):.0f} MB |")

two = [(p, h, r, sm) for p, h, r, sm in runs if any(x["ck_passes"] > 1 for x in r) and any("ck_pass1" in x for x in r)]
if two:
    print("\n**Two-pass edits: where the checkpoint time goes**\n")
    print("| Case | Engine | Pass 1 from the nearest checkpoint | Pass 2 from \\begin{document} | Cold, 2 passes |")
    print("|---|---|---|---|---|")
    for p, head, rows, summ in two:
        sub = [r for r in rows if r["ck_passes"] > 1]
        p1 = med(r["ck_pass1"] for r in sub)
        p2 = med(r["ck"] - r["ck_pass1"] for r in sub)
        print(f"| {summ['case']} | {summ['engine']} | {s(p1)} | {s(p2)} | {s(med(r['cold'] for r in sub))} |")

longs = [(p, h, r, sm) for p, h, r, sm in runs if sm["case"] == "thesisd"]
if longs:
    print("\n**Long document: time against edit position (one pass)**\n")
    print("| Engine | Position | Edits | Checkpoint (median) | Cold (median) | vs cold |")
    print("|---|---|---|---|---|---|")
    for p, head, rows, summ in longs:
        for lo, hi in ((0, .25), (.25, .5), (.5, .75), (.75, 1.01)):
            sub = [r for r in rows if lo <= r["pos"] < hi and r["ck_passes"] == 1]
            if sub:
                c, k = med(r["cold"] for r in sub), med(r["ck"] for r in sub)
                print(f"| {summ['engine']} | {lo * 100:.0f}–{min(hi, 1) * 100:.0f}% | {len(sub)} | {s(k)} | {s(c)} | {pct(k, c)} |")

print("\n**Main line** (the previous version's compile, laying the checkpoints) against one stock cold pass:\n")
print("| Case | Engine | Cold pass | Main line | Checkpoints | PSS |")
print("|---|---|---|---|---|---|")
for p, head, rows, summ in runs:
    if head:
        print(f"| {summ['case']} | {summ['engine']} | {s(head['cold_pass1'])} | {s(head['main_line'])} | "
              f"{head['checkpoints']} | {head['pss_mb']:.0f} MB |")
