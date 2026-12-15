#!/usr/bin/env python3
"""#318 E2c (8 Dec 2026, Omar): cold against resume-from-a-fork-checkpoint, per one-word edit.

Cold is e2a's: production's path with the installed (stock) engine. The preamble format for pdfLaTeX, the previous
compile's .aux/.out/.toc kept, one pass, a second only if the .aux changed or the log asks.

Checkpoint: the patched engine (lilia-ckpt.c) compiled the first version once more with the kept files in place. That
run, the main line, forked a frozen copy of itself before reading the \\begin{document} line, the \\end{document} line,
and every n lines of the body between them (n = body lines / 32). The edits then come one after another (v1, v2, v3...),
as in a real session:
  pass 1: every checkpoint after the newest usable one before the edited line is killed; that one resumes, reading the
          edited file from its line on, and lays fresh checkpoints as it goes (their cost is in its time);
  pass 2 (only if the .aux changed or the log asks, as production): the \\begin{document} checkpoint resumes with the
          new .aux/.toc in place, after killing every body checkpoint (they were made with the old ones).
A checkpoint is usable only if the kept files it was made with are the ones in place now (\\begin{document} is always
usable: it comes before anything reads them). Time = from sending the request to the resumer's exit (its PDF closed).

Every checkpoint PDF is compared byte for byte with the cold PDF of the same edited source, built in the same folder
path (SOURCE_DATE_EPOCH=0, FORCE_SOURCE_DATE=1). A mismatch is a failure, never a result.

Usage: e2c.py <case.tex> [edits=5] [engine=pdflatex]
Environment: E2C_BIN (folder with the patched pdflatex/lualatex), E2C_CKPTS (32), E2_CPUS, E2_WORK.
"""
import glob, hashlib, json, os, random, signal, statistics, subprocess, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import e2a  # noqa: E402  (its ENGINE comes from sys.argv[3], like ours)

ENGINE = e2a.ENGINE
BIN = os.environ.get("E2C_BIN", "/tmp/tl-ckpt/bin/x86_64-linux")    # make-engines.sh <build> /tmp/tl-ckpt
SPREAD = int(os.environ.get("E2C_CKPTS", "32"))
# inline: the timed resumer lays the fresh checkpoints itself (their cost is in its time).
# background: the timed resumer lays none; then a second, untimed resume of the same edit from the same checkpoint lays
#             them (production would run it in its own sandbox view right after answering). Its PDF is checked too.
LAY = os.environ.get("E2C_LAY", "background")


def patched_env(wd, ckdir, main, begin, end, every):
    e = e2a.env(wd)
    e["PATH"] = BIN + ":" + e["PATH"]
    e.update({"LILIA_CKPT_DIR": ckdir, "LILIA_CKPT_FILE": main, "LILIA_CKPT_FROM": str(begin),
              "LILIA_CKPT_FORCE": f"{begin},{end}", "LILIA_CKPT_EVERY": str(every), "LILIA_CKPT_MAX": "64"})
    return e


def tag(kept):
    h = hashlib.md5()
    for ext in sorted(kept):
        h.update(ext.encode() + b"\0" + hashlib.md5(kept[ext]).digest())
    return h.hexdigest()


def build_format_with(binpath, latex, out):
    """e2a.build_format, but with the given engine first in PATH (a format belongs to the binary that dumped it)."""
    old = os.environ["PATH"]
    os.environ["PATH"] = binpath + ":" + old
    try:
        return e2a.build_format(latex, out)
    finally:
        os.environ["PATH"] = old


def put(path, data):
    """Write through a new file and a rename: a checkpoint may still hold the old file open."""
    tmp = path + ".new"
    with open(tmp, "w" if isinstance(data, str) else "wb") as f:
        f.write(data)
    os.replace(tmp, path)


def reset(wd, kept, tex):
    e2a.clean(wd)                         # unlinks only: files the checkpoints hold stay theirs
    for ext, b in kept.items():
        put(wd + "/document" + ext, b)
    put(wd + "/document.tex", tex)


class Checkpoints:
    """The live checkpoints: line -> pid, and the kept files (tag) each was made with."""

    def __init__(self, d):
        self.dir, self.live = d, {}
        os.makedirs(d, exist_ok=True)
        for p in glob.glob(d + "/*"):
            os.remove(p)

    def collect(self, after, tg):
        """Pick up the checkpoints a run laid (lines > after)."""
        for m in glob.glob(self.dir + "/*.meta"):
            line, off, pid, nfds = map(int, open(m).read().split())
            if line > after and (line not in self.live or self.live[line]["pid"] != pid):
                self.live[line] = {"pid": pid, "tag": tg}

    def kill_after(self, line):
        for n in [n for n in self.live if n > line]:
            try:
                os.kill(self.live[n]["pid"], signal.SIGKILL)
            except ProcessLookupError:
                pass
            for ext in (".ctl", ".meta"):
                if os.path.exists(f"{self.dir}/{n}{ext}"):
                    os.remove(f"{self.dir}/{n}{ext}")
            del self.live[n]

    def stop(self):
        self.kill_after(-1)

    def pss_kb(self):
        tot = 0
        for c in self.live.values():
            try:
                for l in open(f"/proc/{c['pid']}/smaps_rollup"):
                    if l.startswith("Pss:"):
                        tot += int(l.split()[1])
            except OSError:
                pass
        return tot

    def resume(self, line, wd, lay=True):
        ack = self.dir + f"/ack-{os.getpid()}"
        if os.path.exists(ack):
            os.remove(ack)
        os.mkfifo(ack)
        t = time.perf_counter()
        with open(self.dir + f"/{line}.ctl", "w") as c:
            c.write(f"R {int(lay)} {wd}/document.tex\t{ack}\n")
        with open(ack) as a:
            rc = int(a.read().strip() or 255)
        took = time.perf_counter() - t
        os.remove(ack)
        return took, rc


def short_candidates(tex):
    """Last resort (F-038, one body line): after a few edits the words swapped in ("a", "it") are under four letters,
    so take any word outside maths and arguments."""
    lines = tex.split("\n")
    begin = next(k for k, l in enumerate(lines) if l.lstrip().startswith(r"\begin{document}"))
    out, maths = [], False
    env = e2a.re.compile(r"\\(begin|end)\{(equation|align|gather|multline|displaymath|eqnarray)\*?\}")
    for i in range(begin + 1, len(lines)):
        code = lines[i].split("%")[0]
        for m in env.finditer(code):
            maths = m.group(1) == "begin"
        if maths or not code.strip() or code.strip().startswith("\\"):
            continue
        for m in e2a.re.finditer(r"(?<![\\\w@-])[^\W\d_]+(?![\w-])", code):
            before = code[:m.start()]
            if before.count("{") == before.count("}") and before.count("$") % 2 == 0:
                out.append((i, m.start(), m.end()))
    return out


def text_lines(pdf):
    """Typeset lines (pdftotext), to tell edits that reflow from edits that don't."""
    r = subprocess.run(["pdftotext", "-layout", pdf, "-"], capture_output=True, text=True, errors="replace")
    return sum(1 for l in r.stdout.split("\n") if l.strip())


def main():
    src = sys.argv[1]
    n = int(sys.argv[2]) if len(sys.argv) > 2 else 5
    name = os.path.splitext(os.path.basename(src))[0]
    base = os.path.join(e2a.WORK, f"{name}-{ENGINE}-ck")
    os.makedirs(base, exist_ok=True)
    latex = open(src, encoding="utf-8").read()
    if ENGINE == "pdflatex":
        fmt, _ = e2a.build_format(latex, base + "/fmt")                   # stock engine's format
        pfmt, _ = build_format_with(BIN, latex, base + "/pfmt")          # patched engine's format
        v1 = e2a.with_end_of_dump(latex)
    else:
        fmt = pfmt = None
        v1 = latex
    wd = base + "/run"
    lines1 = v1.split("\n")
    begin = next(k for k, l in enumerate(lines1) if l.lstrip().startswith(r"\begin{document}")) + 1   # 1-based
    end = max(k for k, l in enumerate(lines1) if l.lstrip().startswith(r"\end{document}")) + 1
    every = max(1, (end - begin) // SPREAD)

    e2a.clean(wd)
    e2a.cold_pass(wd, v1, fmt)
    e2a.cold_pass(wd, v1, fmt)
    kept = e2a.snap(wd)
    prev_lines = text_lines(wd + "/document.pdf")

    # One cold pass of v1 with the kept files (stock), against the main line (patched, laying checkpoints).
    reset(wd, kept, v1)
    c1, _ = e2a.cold_pass(wd, v1, fmt)
    ck = Checkpoints(base + "/ck")
    reset(wd, kept, v1)
    t = time.perf_counter()
    mlrc = subprocess.run(e2a.wrap(e2a.args(wd + "/document.tex", wd, pfmt), wd, pfmt), cwd=wd,
                          env=patched_env(wd, ck.dir, wd + "/document.tex", begin, end, every),
                          stdout=subprocess.DEVNULL, stderr=open(base + "/engine-stderr.log", "w")).returncode
    ml = time.perf_counter() - t
    ck.collect(0, tag(kept))
    print(json.dumps({"main_line": round(ml, 3), "cold_pass1": round(c1, 3), "rc": mlrc, "checkpoints": len(ck.live),
                      "pss_mb": round(ck.pss_kb() / 1024, 1), "begin": begin, "end": end, "every": every}), flush=True)
    if begin not in ck.live:
        ck.stop()
        sys.exit("no checkpoint at \\begin{document}")

    rnd = random.Random(f"318-e2-{name}")
    rows = []
    prev = v1
    try:
        for k in range(n):
            cands = e2a.candidates(prev) or e2a.heading_candidates(prev) or short_candidates(prev)
            line, s0, e0 = rnd.choice(cands)
            ls = prev.split("\n")
            old = ls[line][s0:e0]
            new = rnd.choice([w for w in e2a.WORDS if w.lower() != old.lower()])
            ls[line] = ls[line][:s0] + new + ls[line][e0:]
            v2 = "\n".join(ls)
            L = line + 1

            ct, cp, crc = e2a.compile_like_production(wd, v2, fmt, kept, warm=False)
            cold_pdf = open(wd + "/document.pdf", "rb").read() if os.path.exists(wd + "/document.pdf") else None
            cold_kept = e2a.snap(wd)
            cur_lines = text_lines(wd + "/document.pdf") if cold_pdf else None

            tg = tag(kept)
            at = max(l for l, c in ck.live.items() if l <= L and (c["tag"] == tg or l == begin))
            ck.kill_after(at)
            reset(wd, kept, v2)
            inline = LAY == "inline"
            kt, krc = ck.resume(at, wd, inline)
            ck.collect(at, tg)
            kp, p1, kt1 = 1, e2a.snap(wd), kt
            if p1 != kept or e2a.needs_rerun(wd):
                tg2 = tag(p1)
                ck.kill_after(begin)
                kt2, krc = ck.resume(begin, wd, inline)   # pass 2: the new .aux is in place, read at \begin{document}
                ck.collect(begin, tg2)
                kt += kt2
                kp = 2
            ck_pdf = open(wd + "/document.pdf", "rb").read() if os.path.exists(wd + "/document.pdf") else None
            bg, bg_same = None, None
            if not inline:
                # The untimed re-run that lays the fresh checkpoints, from the same state as the timed one.
                if kp == 1:
                    reset(wd, kept, v2)
                    bg, _ = ck.resume(at, wd, True)
                    ck.collect(at, tg)
                else:
                    reset(wd, p1, v2)
                    bg, _ = ck.resume(begin, wd, True)
                    ck.collect(begin, tg2)
                bg_same = os.path.exists(wd + "/document.pdf") and open(wd + "/document.pdf", "rb").read() == cold_pdf
            rows.append({"edit": k, "line": L, "pos": round((L - begin) / (end - begin), 3), "from": at,
                         "old": old, "new": new, "reflow": cur_lines != prev_lines if cur_lines is not None else None,
                         "cold": ct, "cold_passes": cp, "cold_rc": crc, "ck": kt, "ck_passes": kp, "ck_rc": krc,
                         "identical": cold_pdf is not None and cold_pdf == ck_pdf, "ck_pass1": kt1, "bg": bg, "bg_identical": bg_same,
                         "kept_same": e2a.snap(wd) == cold_kept, "checkpoints": len(ck.live),
                         "pss_mb": round(ck.pss_kb() / 1024, 1), "pdf_bytes": len(cold_pdf or b"")})
            print(json.dumps(rows[-1]), flush=True)
            kept, prev, prev_lines = cold_kept, v2, cur_lines
    finally:
        ck.stop()
    cm = statistics.median(r["cold"] for r in rows)
    km = statistics.median(r["ck"] for r in rows)
    print("SUMMARY " + json.dumps({"case": name, "engine": ENGINE, "edits": n, "spread": SPREAD, "lay": LAY, "every": every,
                                   "cpus": e2a.CPUS, "main_line": round(ml, 3), "cold_pass1": round(c1, 3),
                                   "cold_median": round(cm, 3), "ck_median": round(km, 3),
                                   "ck_vs_cold": round(km / cm - 1, 3),
                                   "identical": sum(r["identical"] for r in rows),
                                   "bg_identical": sum(bool(r["bg_identical"]) for r in rows) if LAY != "inline" else None,
                                   "bg_median": round(statistics.median(r["bg"] for r in rows), 3) if LAY != "inline" else None,
                                   "pos_median": statistics.median(r["pos"] for r in rows),
                                   "reflow": sum(bool(r["reflow"]) for r in rows),
                                   "second_pass": sum(r["ck_passes"] > 1 for r in rows),
                                   "max_checkpoints": max(r["checkpoints"] for r in rows),
                                   "max_pss_mb": max(r["pss_mb"] for r in rows)}), flush=True)


if __name__ == "__main__":
    main()
