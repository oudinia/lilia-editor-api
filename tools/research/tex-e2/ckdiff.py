"""Unchanged document: is each checkpoint's resume byte-identical to a plain compile with the same kept files?
Usage: ckdiff.py <case.tex> <pdflatex|lualatex>. It found the getcwd() trap (README)."""
import os, sys, subprocess, shutil
sys.argv = [sys.argv[0], sys.argv[1], "1", sys.argv[2]]
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import e2a, e2c
src, eng = sys.argv[1], sys.argv[3]
latex = open(src).read(); base = os.path.join(e2a.WORK, f"ckdiff-{eng}"); os.makedirs(base, exist_ok=True)
pfmt = e2c.build_format_with(e2c.BIN, latex, base + "/pfmt")[0] if eng == "pdflatex" else None
v1 = e2a.with_end_of_dump(latex) if eng == "pdflatex" else latex
L = v1.split("\n")
begin = next(k for k, l in enumerate(L) if l.lstrip().startswith(r"\begin{document}")) + 1
end = max(k for k, l in enumerate(L) if l.lstrip().startswith(r"\end{document}")) + 1
wd = base + "/run"; e2a.clean(wd)
env0 = e2c.patched_env(wd, base + "/x", wd + "/document.tex", begin, end, 1); del env0["LILIA_CKPT_DIR"]
for i in range(2):
    open(wd + "/document.tex", "w").write(v1)
    subprocess.run(e2a.args(wd + "/document.tex", wd, pfmt), cwd=wd, env=env0, stdout=subprocess.DEVNULL)
kept = e2a.snap(wd)
e2c.reset(wd, kept, v1)
subprocess.run(e2a.args(wd + "/document.tex", wd, pfmt), cwd=wd, env=env0, stdout=subprocess.DEVNULL)
shutil.copy(wd + "/document.pdf", base + "/plain.pdf")
ck = e2c.Checkpoints(base + "/ck"); e2c.reset(wd, kept, v1)
subprocess.run(e2a.args(wd + "/document.tex", wd, pfmt), cwd=wd, env=e2c.patched_env(wd, ck.dir, wd + "/document.tex", begin, end, max(1, (end-begin)//4)), stdout=subprocess.DEVNULL, stderr=open(base+"/stderr.log","w"))
shutil.copy(wd + "/document.pdf", base + "/mainline.pdf")
ck.collect(0, "")
for line in sorted(ck.live):
    e2c.reset(wd, kept, v1)
    t, rc = ck.resume(line, wd, False)
    shutil.copy(wd + "/document.pdf", base + f"/r{line}.pdf")
    r = subprocess.run(["cmp", base + "/plain.pdf", base + f"/r{line}.pdf"], capture_output=True, text=True)
    print(line, rc, round(t, 3), "same" if r.returncode == 0 else r.stdout.strip() + r.stderr.strip())
print("mainline", subprocess.run(["cmp", base + "/plain.pdf", base + "/mainline.pdf"], capture_output=True, text=True).stdout.strip() or "same")
ck.stop()
