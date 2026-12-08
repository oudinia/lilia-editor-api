"""Where warm C-003 spends its time: the warm compile of the real body against an empty body (\\end{document} only),
so the difference is the body itself (typesetting and shipping its pages) and the rest is the fixed end cost."""
import os, statistics, sys
sys.argv = [sys.argv[0], sys.argv[1], "1", sys.argv[2]]
import e2a
src, engine = sys.argv[1], sys.argv[3]
name = os.path.splitext(os.path.basename(src))[0]
base = os.path.join(e2a.WORK, f"{name}-{engine}-prof"); os.makedirs(base, exist_ok=True)
latex = open(src, encoding="utf-8").read()
if engine == "pdflatex":
    fmt, _ = e2a.build_format(latex, base + "/fmt"); v1 = e2a.with_end_of_dump(latex)
else:
    fmt, v1 = None, latex
head, body = e2a.split_at_begin(v1)
empty = head + "\\end{document}\n"
wd = base + "/run"
e2a.clean(wd); e2a.cold_pass(wd, v1, fmt); e2a.cold_pass(wd, v1, fmt); kept = e2a.snap(wd)
res = {"full": [], "empty": []}
for _ in range(9):
    for k, tex in (("full", v1), ("empty", empty)):
        e2a.clean(wd); e2a.restore(wd, kept)
        t, rc = e2a.warm_pass(wd, tex, fmt)
        res[k].append(t)
f, e = statistics.median(res["full"]), statistics.median(res["empty"])
print(f"{name} {engine}: warm full body {f:.3f}s, warm empty body {e:.3f}s, body itself {f-e:.3f}s (9 runs, medians)")
