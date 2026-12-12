#!/usr/bin/env python3
"""Why didn't the answer hand off? For each checkpoint line with both <n>.dig (old run) and <n>.ans (the answer),
list the regions whose hashes differ, and map differing 64-byte pieces of .data/.bss to pdfTeX's symbols.
Usage: e2b-why.py <keep-dir> [pdftex.debug]"""
import bisect, glob, os, re, subprocess, sys

d = sys.argv[1]
dbg = sys.argv[2] if len(sys.argv) > 2 else os.path.join(os.path.dirname(os.path.abspath(__file__)), "pdftex.debug")
syms, starts = [], {}
for l in subprocess.run(["nm", "-S", "--defined-only", dbg], capture_output=True, text=True).stdout.split("\n"):
    p = l.split()
    if len(p) == 4 and p[2] in "bBdD":
        syms.append((int(p[0], 16), int(p[1], 16), p[3]))
    elif len(p) == 3 and p[2] in ("__bss_start", "__data_start"):
        starts[p[2]] = int(p[0], 16)
syms.sort()
keys = [s[0] for s in syms]


PIECE = int(os.environ.get("LILIA_CKPT_PIECES", "64") or 64)
PIECE = PIECE if PIECE >= 4 else 64


def names(addr, n=PIECE):
    out = set()
    i = bisect.bisect_right(keys, addr + n) - 1
    while i >= 0 and syms[i][0] + max(syms[i][1], 1) > addr:
        if syms[i][0] < addr + n:
            out.add(syms[i][2])
        i -= 1
    return sorted(out) or ["?"]


def load(p):
    reg, pieces = {}, {}
    for l in open(p):
        t = l.split()
        if t[0] == "region":
            reg[t[1]] = t[2]
        elif t[0] == "piece":
            pieces[(t[1], int(t[2], 16))] = t[3]
        elif t[0] == "pdf":
            reg["(pdf gone ptr objptr)"] = " ".join(t[1:4])
    return reg, pieces


for a in sorted(glob.glob(d + "/*.ans"), key=lambda p: int(re.findall(r"(\d+)\.ans", p)[0])):
    n = int(re.findall(r"(\d+)\.ans", a)[0])
    if not os.path.exists(f"{d}/{n}.dig"):
        continue
    ro, po = load(f"{d}/{n}.dig")
    rn, pn = load(a)
    diff = [k for k in ro if ro.get(k) != rn.get(k)]
    syml = set()
    for (sec, off), h in po.items():
        if pn.get((sec, off)) != h:
            base = starts["__bss_start" if sec == "bss" else "__data_start"]
            syml.update(names(base + off))
    print(n, "regions:", ",".join(diff) or "none", "| symbols:", ",".join(sorted(syml)))
