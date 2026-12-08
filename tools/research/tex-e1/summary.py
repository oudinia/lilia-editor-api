#!/usr/bin/env python3
"""Summarise an e1.py run into the M1-M4 table (Markdown). Usage: summary.py out.jsonl [label]"""
import collections, json, statistics, sys

rows = [json.loads(l) for l in open(sys.argv[1])]
label = sys.argv[2] if len(sys.argv) > 2 else sys.argv[1]
comp = [r for r in rows if r.get("compiles")]
fails = [r["name"] for r in rows if not r.get("compiles")]
ident = [r for r in comp if r.get("m1_identical")]
notident = [(r["name"], r.get("rec_rc")) for r in comp if not r.get("m1_identical")]


def pct(xs, q):
    xs = sorted(xs)
    return xs[min(len(xs) - 1, int(q * (len(xs) - 1) + 0.5))] if xs else float("nan")


over = [r["m2"]["overhead"] for r in comp if r.get("m2") and r["m2"].get("overhead") is not None]
plain = [r["m2"]["plain"] for r in comp if r.get("m2")]
splits = collections.defaultdict(list)
for r in comp:
    s = (r.get("m2") or {}).get("split")
    if s:
        tot = sum(s.values()) or 1
        for k, v in s.items():
            splits[k].append(v / tot)

edits = [e for r in comp for e in r.get("m3", [])]
ok = [e for e in edits if "error" not in e]
bad = [e for e in edits if "error" in e]
noedit = [r["name"] for r in comp if not r.get("m3")]
pages = [r.get("pages", 0) for r in comp]
multi = [e for r in comp if r.get("pages", 0) > 1 for e in r.get("m3", []) if "error" not in e]

# M4: within each file, a key must always give the same result. Three checks:
#   lines    (hlist, settings) -> the broken lines' own content
#   full     (hlist, settings) -> the whole result, interline glue and penalties included
#   full+ctx (hlist, settings, context) -> the whole result
def m4(keyf, valf):
    keys = conf = 0
    files = []
    for r in comp:
        seen, bad_here = {}, 0
        for k in r.get("keys", []):
            kk, v = keyf(k), valf(k)
            if kk in seen and seen[kk] != v:
                bad_here += 1
            seen.setdefault(kk, v)
        keys += len(seen)
        conf += bad_here
        if bad_here:
            files.append((r["name"], bad_here))
    return keys, conf, files

m4_lines = m4(lambda k: (k[0], k[1]), lambda k: tuple(k[4]))
m4_full = m4(lambda k: (k[0], k[1]), lambda k: k[3])
m4_ctx = m4(lambda k: (k[0], k[1], k[2]), lambda k: k[3])

out = []
w = out.append
w(f"### E1 on {label}: {len(rows)} files, {len(comp)} compile with LuaLaTeX")
w("")
w("| Measure | Result |")
w("|---|---|")
w(f"| M1 passive (PDF byte-identical with and without the recorder, recorder build OK) | {len(ident)} / {len(comp)} |")
w(f"| Recorder errors caught by pcall (all runs) | {sum(r.get('rec_errors', 0) for r in comp)} |")
w(f"| M2 overhead on pass 2 (median, p90, max) | {statistics.median(over):+.1%}, {pct(over, .9):+.1%}, {max(over):+.1%} |")
w(f"| M2 pass 2 without recorder (median) | {statistics.median(plain):.2f} s |")
w("| M2 split of pass 2 (median share) | " + ", ".join(f"{k} {statistics.median(v):.0%}" for k, v in splits.items()) + " |")
w(f"| M3 edits run (5 per file with a body paragraph) | {len(ok)} ok, {len(bad)} edited build failed, {len(noedit)} files with no candidate |")
if ok:
    cp = collections.Counter(e["changed_paras"] for e in ok)
    w("| M3 paragraphs changed per edit | " + ", ".join(f"{k}: {v}" for k, v in sorted(cp.items())) + " |")
    w(f"| M3 share of pages unchanged (median, min) | {statistics.median(e['unchanged_share'] for e in ok):.0%}, "
      f"{min(e['unchanged_share'] for e in ok):.0%} |")
    w(f"| M3 documents with more than one page | {sum(1 for p in pages if p > 1)} of {len(comp)} (max {max(pages)} pages); "
      f"{len(multi)} edits there |")
    if multi:
        w(f"| M3 on multi-page documents: changed pages per edit | "
          + ", ".join(f"{k}: {v}" for k, v in sorted(collections.Counter(e['changed_pages'] for e in multi).items())) + " |")
w(f"| M4 keys seen (hlist + settings) | {m4_lines[0]} |")
w(f"| M4 conflicts: same key, different line content | {m4_lines[1]} |")
w(f"| M4 conflicts: same key, different full result (glue and penalties between lines) | {m4_full[1]} |")
w(f"| M4 conflicts with the context in the key ({m4_ctx[0]} keys) | {m4_ctx[1]} |")
w("")
if fails:
    w(f"Don't compile with LuaLaTeX ({len(fails)}): " + ", ".join(fails))
if notident:
    w("Not identical: " + ", ".join(f"{n} (rec rc {rc})" for n, rc in notident))
for label_, res in (("lines", m4_lines), ("full", m4_full), ("full+ctx", m4_ctx)):
    if res[2]:
        w(f"M4 {label_} conflicts: " + ", ".join(f"{n} ({c})" for n, c in res[2]))
if bad:
    w("Edited builds failed: " + ", ".join(sorted({e.get('old', '?') for e in bad})))
print("\n".join(out))
