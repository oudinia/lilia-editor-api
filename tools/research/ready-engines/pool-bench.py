#!/usr/bin/env python3
"""#318 deliverable (8 Dec 2026, Omar): a pool of ready engines, measured the way production compiles.

Production today, per compile: a fresh engine process per pass, pdflatex with the document's preamble format
(DocumentFormats), pass 1 from the kept .aux (PassState), pass 2 (and 3) when the .aux changed or the log asks.

The pool: processes started ahead, each in its own empty folder, inside the same sandbox, with the same arguments,
the format given. Its input file is a named pipe, so the engine loads its format and blocks opening the pipe. A pass
takes a ready process: the compile's files are moved into its folder (renames), the .tex is written into the pipe,
the process exits; the next pass takes another ready process and the files move again. Nothing in the process knows
the document before the request.

head-early (for comparison): the open document's next pass 1 is predictable, so its head (up to \\begin{document},
with the kept .aux) is fed before the request; only the body is timed.

Every PDF is compared with a cold compile run in the same folder (pdfTeX's /ID holds the output path).

Usage: pool-bench.py <case.tex> [edits=5] [pdflatex|lualatex]
Environment: E2_SANDBOX=1 (production's bwrap arguments), E2_CPUS, E2_WORK.
"""
import json, os, random, shutil, statistics, subprocess, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tex-e2"))  # e2a.py (#787)
import e2a  # noqa: E402

WAIT = 1.5      # a ready process has been idle this long before the request


class Ready:
    """One process started ahead in its own folder, blocked opening document.tex (a named pipe)."""

    def __init__(self, base, fmt):
        self.dir = f"{base}/slot-{os.getpid()}-{time.monotonic_ns()}"
        os.makedirs(self.dir)
        self.fifo = self.dir + "/document.tex"
        os.mkfifo(self.fifo)
        self.p = subprocess.Popen(e2a.wrap(e2a.args(self.fifo, self.dir, fmt, pipe=True), self.dir, fmt),
                                  cwd=self.dir, env=e2a.env(self.dir), stdout=subprocess.DEVNULL,
                                  stderr=subprocess.DEVNULL)

    def run(self, src_dir, tex, head=None):
        """Move src_dir's files in, write the .tex into the pipe, wait. Returns (seconds, rc). With head given, the
        head was written already and only the rest is."""
        t = time.perf_counter()
        if head is None:
            move_files(src_dir, self.dir)
            f = open(self.fifo, "w")
        else:
            f = self.f
        f.write(tex if head is None else tex[len(head):])
        f.close()
        rc = self.p.wait(timeout=180)
        took = time.perf_counter() - t
        os.remove(self.fifo)
        return took, rc

    def feed_head(self, src_dir, head):
        move_files(src_dir, self.dir)
        self.f = open(self.fifo, "w")
        self.f.write(head)
        self.f.flush()

    def kill(self):
        try:
            self.p.kill()
            self.p.wait()
        except Exception:
            pass
        shutil.rmtree(self.dir, ignore_errors=True)


SANDBOX_OWN = {"document.tex", ".texmf-var", ".texmf-config"}   # the pipe, and folders the sandbox makes itself


def move_files(a, b):
    for n in os.listdir(a):
        if n not in SANDBOX_OWN:
            os.rename(f"{a}/{n}", f"{b}/{n}")


def passes(base, tex, fmt, kept, mode):
    """One compile like production. Returns (seconds, passes, rc, folder holding the result)."""
    wd = f"{base}/req"
    e2a.clean(wd)
    e2a.restore(wd, kept)
    head = e2a.split_at_begin(tex)[0] if mode == "head-early" else None
    if mode == "cold":
        open(wd + "/document.tex", "w").write(tex)
        t, rc = e2a.cold_pass(wd, tex, fmt)
        here = wd
    else:
        r1, r2 = Ready(base, fmt), Ready(base, fmt)    # the pool holds two ready processes for this format
        if head is not None:
            r1.feed_head(wd, head)
        time.sleep(WAIT)
        t, rc = r1.run(wd, tex, head)
        here = r1.dir
    n = 1
    if e2a.snap(here) != kept or e2a.needs_rerun(here):
        if mode == "cold":
            t2, rc = e2a.cold_pass(here, tex, fmt)
        else:
            t2, rc = r2.run(here, tex)
            shutil.rmtree(here)
            here = r2.dir
        t += t2
        n = 2
    if mode != "cold":
        for r in (r1, r2):
            if r.dir != here:
                r.kill()
    return t, n, rc, here


def cold_in(folder, tex, fmt, kept):
    """A cold compile like production, in <folder> (cleared first): the reference bytes."""
    for x in os.listdir(folder):
        p = f"{folder}/{x}"
        shutil.rmtree(p) if os.path.isdir(p) else os.remove(p)
    e2a.restore(folder, kept)
    open(folder + "/document.tex", "w").write(tex)
    e2a.cold_pass(folder, tex, fmt)
    if e2a.snap(folder) != kept or e2a.needs_rerun(folder):
        e2a.cold_pass(folder, tex, fmt)
    return open(folder + "/document.pdf", "rb").read() if os.path.exists(folder + "/document.pdf") else None


def main():
    src = sys.argv[1]
    n = int(sys.argv[2]) if len(sys.argv) > 2 else 5
    name = os.path.splitext(os.path.basename(src))[0]
    base = os.path.join(e2a.WORK, f"{name}-{e2a.ENGINE}-pool")
    shutil.rmtree(base, ignore_errors=True)
    os.makedirs(base)
    latex = open(src, encoding="utf-8").read()
    fmt = None
    if e2a.ENGINE == "pdflatex":            # production builds preamble formats for pdflatex only
        fmt, _ = e2a.build_format(latex, base + "/fmt")
        latex = e2a.with_end_of_dump(latex)
    wd = base + "/req"
    e2a.clean(wd)
    e2a.cold_pass(wd, latex, fmt)
    e2a.cold_pass(wd, latex, fmt)
    kept = e2a.snap(wd)
    rnd = random.Random(f"318-pool-{name}")
    rows, prev = [], latex
    for k in range(n):
        cands = e2a.candidates(prev) or e2a.heading_candidates(prev)
        line, s0, e0 = rnd.choice(cands)
        ls = prev.split("\n")
        old = ls[line][s0:e0]
        new = rnd.choice([w for w in e2a.WORDS if w.lower() != old.lower()])
        ls[line] = ls[line][:s0] + new + ls[line][e0:]
        v2 = "\n".join(ls)
        row = {"edit": k, "line": line + 1, "old": old, "new": new}
        for mode in ("cold", "pool", "head-early"):
            t, npass, rc, here = passes(base, v2, fmt, kept, mode)
            pdf = open(here + "/document.pdf", "rb").read() if os.path.exists(here + "/document.pdf") else None
            after = e2a.snap(here)
            ref = cold_in(here, v2, fmt, kept)
            row[mode] = round(t, 3)
            row[mode + "_passes"] = npass
            row[mode + "_rc"] = rc
            row[mode + "_identical"] = pdf is not None and pdf == ref
            if mode != "cold":
                shutil.rmtree(here, ignore_errors=True)
        kept, prev = after, v2
        rows.append(row)
        print(json.dumps(row), flush=True)
    s = {"case": name, "engine": e2a.ENGINE, "edits": n, "format": fmt is not None,
         "sandbox": e2a.SANDBOX, "wait": WAIT}
    for mode in ("cold", "pool", "head-early"):
        s[mode + "_median"] = round(statistics.median(r[mode] for r in rows), 3)
        s[mode + "_identical"] = sum(r[mode + "_identical"] for r in rows)
    s["pool_vs_cold"] = round(s["pool_median"] / s["cold_median"] - 1, 3)
    s["head_early_vs_cold"] = round(s["head-early_median"] / s["cold_median"] - 1, 3)
    print("SUMMARY " + json.dumps(s), flush=True)


if __name__ == "__main__":
    main()
