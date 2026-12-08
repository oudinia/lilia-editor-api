#!/usr/bin/env python3
"""Which of TeX's mem words differ between an old and a new checkpoint dump (e2b-diff with E2B_KEEPDUMPS), and who
owns them: token lists reachable from control sequences in eqtb are named.
Usage: e2b-memwhy.py <old-dump> <new-dump>"""
import struct, sys, os, collections
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import importlib.util
spec = importlib.util.spec_from_file_location("d", os.path.join(os.path.dirname(os.path.abspath(__file__)), "e2b-diff.py"))
d = importlib.util.module_from_spec(spec)
sys.argv_saved = sys.argv
spec.loader.exec_module(d)

old, new = sys.argv[1], sys.argv[2]
syms = d.symbols()
po, mo = d.load(old)
pn, mn = d.load(new)
base = min(a for a, b, perm, off, name in mo if name.endswith("/pdftex") and off == 0)
S = {n: base + v for v, s, n in syms}


def g(p, name, n=8):
    return d.word(p, S[name], n)


def sg(x):
    return x - (1 << 32) if x >= 1 << 31 else x


zmem_o, zmem_n = g(po, "zmem"), g(pn, "zmem")
assert zmem_o == zmem_n
zmem = zmem_o
lo, hi, end = sg(g(po, "lomemmax", 4)), sg(g(po, "himemmin", 4)), sg(g(po, "memend", 4))
lo2, hi2, end2 = sg(g(pn, "lomemmax", 4)), sg(g(pn, "himemmin", 4)), sg(g(pn, "memend", 4))
print("old lo/hi/end", lo, hi, end, " new", lo2, hi2, end2)


def mw(p, i):
    v = d.word(p, zmem + 8 * i)
    return sg(v & 0xffffffff), sg(v >> 32)          # LH (info), RH (link)


eqtb = g(po, "zeqtb")
hashp = g(po, "hash")
strpool, strstart = g(po, "strpool"), g(po, "strstart")


def text(p, s):
    a = sg(d.word(p, strstart + 4 * s, 4))
    b = sg(d.word(p, strstart + 4 * (s + 1), 4))
    if b - a > 80 or b < a:
        return f"s{s}"
    return bytes(d.word(p, strpool + i, 1) for i in range(a, b)).decode("latin-1")


def owners(p, top):
    own = {}
    hashtop = sg(g(p, "hashtop", 4))
    for k in range(1, hashtop + 1):
        w = d.word(p, eqtb + 8 * k)
        equiv = sg(w >> 32)
        if hi <= equiv <= end:
            name = None
            q, n = equiv, 0
            while hi <= q <= end and n < 20000 and q not in own:
                if name is None:
                    name = (text(p, sg(d.word(p, hashp + 8 * k) >> 32)) if k >= 514 else f"eqtb{k}")
                own[q] = name
                q = mw(p, q)[1]
                n += 1
    return own


oo, on = owners(po, end), owners(pn, end2)
diffs = []
for i in list(range(0, max(lo, lo2) + 1)) + list(range(min(hi, hi2), max(end, end2) + 1)):
    a, b = mw(po, i), mw(pn, i)
    if a != b:
        diffs.append((i, a, b))
print("differing words:", len(diffs), " lo:", sum(1 for x in diffs if x[0] <= lo), " hi:", sum(1 for x in diffs if x[0] >= hi))
byown = collections.Counter()
for i, a, b in diffs:
    byown[(oo.get(i, "-"), on.get(i, "-"))] += 1
for k, v in byown.most_common(40):
    print(v, k)
print("sample:")
for i, a, b in diffs[:30]:
    print(i, a, b, oo.get(i, "-"), on.get(i, "-"))
