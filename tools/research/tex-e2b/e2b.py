#!/usr/bin/env python3
"""#318 E2b (8 Dec 2026, Omar): e2c's checkpoint resume, plus reuse of the old run's pages once the new run's state
matches the old run's (pdfTeX only).

Every run (main line, answers, re-lays) puts TeX's free lists in a canonical order at every checkpoint line, and a run
that lays checkpoint n writes <n>.dig: a digest of the engine's state there, with the PDF writer's and the output files'
offsets. The answer to an edit at line L resumes from the newest usable checkpoint before L, as in e2c, but is told
to compare from line L+1 on: at the first checkpoint line where its digest equals the old run's, it writes its own
offsets (handoff) and stops (exit 42). Then the old run's \\end{document} checkpoint finishes the document: each output
file is the new run's bytes up to that line plus the old run's bytes after it, the PDF writer's offsets shifted, and
pdfTeX writes the end of the file (fonts, xref) itself. Time = answer resume + that finish. If no line matches, the
answer simply runs to the end, as in e2c.

Afterwards, as in e2c's background mode: the stale checkpoints are killed and an untimed re-run of the same edit lays
fresh checkpoints (and digests). Every PDF, the answer's and the re-run's, is compared byte for byte with the cold PDF
of the same source.

Usage: e2b.py <case.tex> [edits=15] [pdflatex]
Environment: as e2c (E2C_BIN, E2C_CKPTS, E2_CPUS, E2_WORK).
"""
import json, os, random, signal, statistics, subprocess, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tex-e2"))  # e2a, e2c
import e2a  # noqa: E402
import e2c  # noqa: E402

_env = e2c.patched_env


def patched_env(*a, **k):
    e = _env(*a, **k)
    e["LILIA_CKPT_E2B"] = os.environ.get("E2B_MODE", "1")   # 2: the address-free digest
    if os.environ.get("E2B_DIG_EVERY"):                     # mode 2: a state file every this many lines
        e["LILIA_CKPT_DIG_EVERY"] = os.environ["E2B_DIG_EVERY"]
    for v in ("LILIA_CKPT_TRACE", "LILIA_CKPT_UNCLAIMED", "LILIA_CKPT_PIECES"):
        if os.environ.get(v):
            e[v] = os.environ[v]
    return e


e2c.patched_env = patched_env

# E2B_FONTRES=obj: pdftex-fontres.patch names font resources by object number (LILIA_PDF_FONTRES=obj), so the cold
# reference is the patched pdfTeX with the same switch, and each edit also gets a stock compile that fontres-same.py
# compares with it: the two must differ in the font resource names only.
FONTRES = os.environ.get("E2B_FONTRES") == "obj"
if FONTRES:
    os.environ["LILIA_PDF_FONTRES"] = "obj"


class engine:
    """Inside: plain pdflatex is the patched build (E2C_BIN), when FONTRES."""
    def __init__(self, patched):
        self.patched = patched and FONTRES

    def __enter__(self):
        self.path = os.environ["PATH"]
        if self.patched:
            os.environ["PATH"] = e2c.BIN + ":" + self.path

    def __exit__(self, *a):
        os.environ["PATH"] = self.path


def names_only(stock, patched):
    import tempfile
    with tempfile.TemporaryDirectory() as d:
        open(d + "/a.pdf", "wb").write(stock)
        open(d + "/b.pdf", "wb").write(patched)
        r = subprocess.run([sys.executable, os.path.join(os.path.dirname(os.path.abspath(__file__)), "fontres-same.py"),
                            d + "/a.pdf", d + "/b.pdf"], capture_output=True, text=True)
        return r.returncode == 0, (r.stdout or r.stderr).strip()[:200]


class Checkpoints(e2c.Checkpoints):
    def kill_after(self, line):
        for n in [n for n in self.live if n > line]:
            try:
                os.kill(self.live[n]["pid"], signal.SIGKILL)
            except ProcessLookupError:
                pass
            for ext in (".ctl", ".meta", ".dig"):
                if os.path.exists(f"{self.dir}/{n}{ext}"):
                    os.remove(f"{self.dir}/{n}{ext}")
            del self.live[n]
        for f in os.listdir(self.dir):          # mode 2: state files of lines that are not checkpoints
            if f.endswith(".dig") and f[:-4].isdigit() and int(f[:-4]) > line:
                os.remove(f"{self.dir}/{f}")

    def _ask(self, line, msg):
        ack = self.dir + f"/ack-{os.getpid()}"
        if os.path.exists(ack):
            os.remove(ack)
        os.mkfifo(ack)
        t = time.perf_counter()
        with open(self.dir + f"/{line}.ctl", "w") as c:
            c.write(msg.replace("{ack}", ack))
        with open(ack) as a:
            rc = int(a.read().strip() or 255)
        took = time.perf_counter() - t
        os.remove(ack)
        return took, rc

    def answer(self, line, wd, from_line):
        return self._ask(line, f"R 0 {wd}/document.tex\t{{ack}}\t{from_line}\n")

    def finish(self, end, wd):
        return self._ask(end, f"T {self.dir}/handoff\t{wd}/document.tex\t{{ack}}\n")


def handoff_line(d):
    try:
        return int(open(d + "/handoff").readline().split()[1])
    except (OSError, IndexError, ValueError):
        return None


def main():
    src = sys.argv[1]
    n = int(sys.argv[2]) if len(sys.argv) > 2 else 15
    name = os.path.splitext(os.path.basename(src))[0]
    assert e2a.ENGINE == "pdflatex", "E2b is pdfTeX only"
    base = os.path.join(e2a.WORK, f"{name}-{e2a.ENGINE}-e2b")
    os.makedirs(base, exist_ok=True)
    latex = open(src, encoding="utf-8").read()
    fmt, _ = e2a.build_format(latex, base + "/fmt")
    pfmt, _ = e2c.build_format_with(e2c.BIN, latex, base + "/pfmt")
    v1 = e2a.with_end_of_dump(latex)
    wd = base + "/run"
    lines1 = v1.split("\n")
    begin = next(k for k, l in enumerate(lines1) if l.lstrip().startswith(r"\begin{document}")) + 1
    end = max(k for k, l in enumerate(lines1) if l.lstrip().startswith(r"\end{document}")) + 1
    every = max(1, (end - begin) // e2c.SPREAD)

    cfmt = pfmt if FONTRES else fmt            # the cold reference's format
    e2a.clean(wd)
    with engine(True):
        e2a.cold_pass(wd, v1, cfmt)
        e2a.cold_pass(wd, v1, cfmt)
    kept = e2a.snap(wd)
    prev_lines = e2c.text_lines(wd + "/document.pdf")
    e2c.reset(wd, kept, v1)
    with engine(True):
        c1, _ = e2a.cold_pass(wd, v1, cfmt)
    ck = Checkpoints(base + "/ck")
    e2c.reset(wd, kept, v1)
    t = time.perf_counter()
    mlrc = subprocess.run(e2a.wrap(e2a.args(wd + "/document.tex", wd, pfmt), wd, pfmt), cwd=wd,
                          env=patched_env(wd, ck.dir, wd + "/document.tex", begin, end, every),
                          stdout=subprocess.DEVNULL, stderr=open(base + "/engine-stderr.log", "w")).returncode
    ml = time.perf_counter() - t
    ck.collect(0, e2c.tag(kept))
    main_same = os.path.exists(wd + "/document.pdf")
    print(json.dumps({"main_line": round(ml, 3), "cold_pass1": round(c1, 3), "rc": mlrc, "checkpoints": len(ck.live),
                      "pss_mb": round(ck.pss_kb() / 1024, 1), "begin": begin, "end": end, "every": every}), flush=True)
    if begin not in ck.live or end not in ck.live:
        ck.stop()
        sys.exit("no checkpoint at \\begin{document} or \\end{document}")

    rnd = random.Random(f"318-e2-{name}")       # the same edits as e2c
    rows = []
    prev = v1
    try:
        for k in range(n):
            cands = e2a.candidates(prev) or e2a.heading_candidates(prev) or e2c.short_candidates(prev)
            line, s0, e0 = rnd.choice(cands)
            ls = prev.split("\n")
            old = ls[line][s0:e0]
            new = rnd.choice([w for w in e2a.WORDS if w.lower() != old.lower()])
            if os.environ.get("E2B_EDITS"):       # forced edits: [[line0, old, new], ...]
                line, old, new = json.loads(os.environ["E2B_EDITS"])[k]
                s0 = ls[line].index(old)
                e0 = s0 + len(old)
            ls[line] = ls[line][:s0] + new + ls[line][e0:]
            v2 = "\n".join(ls)
            L = line + 1

            stock = None
            if FONTRES:                             # stock pdfTeX, for the names-only check
                e2a.compile_like_production(wd, v2, fmt, kept, warm=False)
                stock = open(wd + "/document.pdf", "rb").read() if os.path.exists(wd + "/document.pdf") else None
            with engine(True):
                ct, cp, crc = e2a.compile_like_production(wd, v2, cfmt, kept, warm=False)
            cold_pdf = open(wd + "/document.pdf", "rb").read() if os.path.exists(wd + "/document.pdf") else None
            cold_kept = e2a.snap(wd)
            cur_lines = e2c.text_lines(wd + "/document.pdf") if cold_pdf else None

            tg = e2c.tag(kept)
            at = max(l for l, c in ck.live.items() if l <= L and (c["tag"] == tg or l == begin))
            e2c.reset(wd, kept, v2)
            if os.path.exists(ck.dir + "/handoff"):
                os.remove(ck.dir + "/handoff")
            # The answer: from the checkpoint before the edit; may hand off at a checkpoint line after it.
            usable_end = end in ck.live and ck.live[end]["tag"] == tg
            kt, krc = ck.answer(at, wd, L + 1 if usable_end else 10 ** 9)
            hand, ft = None, 0.0
            if os.environ.get("E2B_KEEP"):         # debugging: keep the old and the answer's state files
                import shutil
                keep = f"{base}/keep-{k}"
                shutil.rmtree(keep, ignore_errors=True)
                os.makedirs(keep)
                for f in os.listdir(ck.dir):
                    if f.endswith((".dig", ".ans")):
                        shutil.copy(f"{ck.dir}/{f}", keep)
            if krc == 42:
                hand = handoff_line(ck.dir)
                ft, krc = ck.finish(end, wd)
            kt1, kt_resume = kt + ft, kt
            kt = kt1
            ck.kill_after(at)
            ck.collect(at, tg)
            kp, p1 = 1, e2a.snap(wd)
            if p1 != kept or e2a.needs_rerun(wd):
                tg2 = e2c.tag(p1)
                ck.kill_after(begin)
                kt2, krc = ck.resume(begin, wd, False)     # pass 2: plain, from \begin{document}
                ck.collect(begin, tg2)
                kt += kt2
                kp = 2
            ck_pdf = open(wd + "/document.pdf", "rb").read() if os.path.exists(wd + "/document.pdf") else None
            # The untimed re-run that lays the fresh checkpoints and digests.
            if kp == 1:
                e2c.reset(wd, kept, v2)
                bg, _ = ck.resume(at, wd, True)
                ck.collect(at, tg)
            else:
                e2c.reset(wd, p1, v2)
                bg, _ = ck.resume(begin, wd, True)
                ck.collect(begin, tg2)
            bg_same = os.path.exists(wd + "/document.pdf") and open(wd + "/document.pdf", "rb").read() == cold_pdf
            rows.append({"edit": k, "line": L, "pos": round((L - begin) / (end - begin), 3), "from": at,
                         "handoff": hand, "skipped": round((end - hand) / (end - begin), 3) if hand else 0,
                         "old": old, "new": new, "reflow": cur_lines != prev_lines if cur_lines is not None else None,
                         "cold": ct, "cold_passes": cp, "cold_rc": crc, "ck": kt, "ck_resume": kt_resume,
                         "ck_finish": ft, "ck_passes": kp, "ck_rc": krc, "ck_pass1": kt1,
                         "identical": cold_pdf is not None and cold_pdf == ck_pdf, "bg": bg, "bg_identical": bg_same,
                         "kept_same": e2a.snap(wd) == cold_kept, "checkpoints": len(ck.live),
                         "pss_mb": round(ck.pss_kb() / 1024, 1), "pdf_bytes": len(cold_pdf or b"")})
            if FONTRES:
                rows[-1]["stock_names_only"], rows[-1]["stock_check"] = (
                    names_only(stock, cold_pdf) if stock and cold_pdf else (False, "no PDF"))
            print(json.dumps(rows[-1]), flush=True)
            kept, prev, prev_lines = cold_kept, v2, cur_lines
    finally:
        ck.stop()
    cm = statistics.median(r["cold"] for r in rows)
    km = statistics.median(r["ck"] for r in rows)
    print("SUMMARY " + json.dumps({"case": name, "engine": e2a.ENGINE, "edits": n, "spread": e2c.SPREAD, "lay": "e2b",
                                   "every": every, "cpus": e2a.CPUS, "main_line": round(ml, 3),
                                   "cold_pass1": round(c1, 3), "cold_median": round(cm, 3), "ck_median": round(km, 3),
                                   "ck_vs_cold": round(km / cm - 1, 3),
                                   "identical": sum(r["identical"] for r in rows),
                                   "bg_identical": sum(bool(r["bg_identical"]) for r in rows),
                                   "bg_median": round(statistics.median(r["bg"] for r in rows), 3),
                                   "handoffs": sum(r["handoff"] is not None for r in rows),
                                   "pos_median": statistics.median(r["pos"] for r in rows),
                                   "reflow": sum(bool(r["reflow"]) for r in rows),
                                   "second_pass": sum(r["ck_passes"] > 1 for r in rows),
                                   "max_checkpoints": max(r["checkpoints"] for r in rows),
                                   "max_pss_mb": max(r["pss_mb"] for r in rows)}), flush=True)


if __name__ == "__main__":
    main()
