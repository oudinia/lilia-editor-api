"""Resume time from each checkpoint of an unchanged document, no laying: where the resumer's time goes.
Usage: ckmap.py <case.tex> <pdflatex|lualatex>   (N=16 checkpoints spread over the body; E2_CPUS, E2C_BIN)
On C-003 it found pdftex.map: read at the first page, 0.11 s of every resume until LILIA_CKPT_PRELOAD."""
import os, sys, time, subprocess, json
sys.argv = [sys.argv[0], sys.argv[1], "1", sys.argv[2]]
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import e2a, e2c
src, eng = sys.argv[1], sys.argv[3]
latex = open(src).read()
base = os.path.join(e2a.WORK, f"ckmap-{eng}")
os.makedirs(base, exist_ok=True)
if eng == "pdflatex":
    pfmt, _ = e2c.build_format_with(e2c.BIN, latex, base + "/pfmt"); v1 = e2a.with_end_of_dump(latex)
else:
    pfmt = None; v1 = latex
L = v1.split("\n")
begin = next(k for k, l in enumerate(L) if l.lstrip().startswith(r"\begin{document}")) + 1
end = max(k for k, l in enumerate(L) if l.lstrip().startswith(r"\end{document}")) + 1
wd = base + "/run"
e2a.clean(wd)
env = e2c.patched_env(wd, base + "/x", wd + "/document.tex", begin, end, 1); del env["LILIA_CKPT_DIR"]
for i in range(2):
    open(wd + "/document.tex", "w").write(v1)
    subprocess.run(e2a.wrap(e2a.args(wd + "/document.tex", wd, pfmt), wd, pfmt), cwd=wd, env=env, stdout=subprocess.DEVNULL)
kept = e2a.snap(wd)
ck = e2c.Checkpoints(base + "/ck")
e2c.reset(wd, kept, v1)
every = max(1, (end - begin) // int(os.environ.get("N", "16")))
subprocess.run(e2a.wrap(e2a.args(wd + "/document.tex", wd, pfmt), wd, pfmt), cwd=wd,
               env=e2c.patched_env(wd, ck.dir, wd + "/document.tex", begin, end, every), stdout=subprocess.DEVNULL)
ck.collect(0, "")
ref = None
for line in sorted(ck.live):
    ts = []
    for r in range(3):
        e2c.reset(wd, kept, v1)
        t, rc = ck.resume(line, wd, False)
        ts.append(t)
    print(json.dumps({"line": line, "pos": round((line - begin) / (end - begin), 2), "t": round(sorted(ts)[1], 3), "rc": rc}), flush=True)
ck.stop()
