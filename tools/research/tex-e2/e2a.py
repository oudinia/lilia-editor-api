#!/usr/bin/env python3
"""#318 E2a (8 Dec 2026, Omar): pdfLaTeX, cold against warm-on-a-pipe, per one-word edit.

Cold is production's path (16 Nov): the preamble format (mylatexformat, dumped at Lilia's DumpEnd), the previous
compile's .aux/.out kept, one pass, a second only if the .aux changed or the log asks.
Warm is the same compile, except the engine was started before the request: the format loaded, the rest of the preamble
and \\begin{document} already read from a named pipe (`-no-parse-first-line`, or web2c opens the pipe twice and hangs).
When the request comes, only the body is written into the pipe. Time = from writing the body to the PDF being closed.

Every warm PDF is compared byte for byte with the cold PDF of the same edited source, built in the same folder path
(SOURCE_DATE_EPOCH=0, FORCE_SOURCE_DATE=1).

Usage: e2a.py <case.tex> [edits=5] [engine=pdflatex]
"""
import json, os, random, re, shutil, statistics, subprocess, sys, time

ENGINE = sys.argv[3] if len(sys.argv) > 3 else "pdflatex"
WORK = os.environ.get("E2_WORK", "/tmp/e2w")
KEEP = [".aux", ".out", ".toc", ".lof", ".lot", ".nav", ".snm"]
WORDS = ["significantly", "a", "example", "notwithstanding", "data", "remarkably", "it"]


SANDBOX = os.environ.get("E2_SANDBOX") == "1"     # production's bwrap arguments (TexProcessRunner.SandboxArguments)
CPUS = os.environ.get("E2_CPUS")                   # taskset -c <list>: pin the engine, for a quieter median


def kpse(var):
    return subprocess.run(["kpsewhich", f"-var-value={var}"], capture_output=True, text=True).stdout.strip()


TEX_RO = [d for d in (kpse(v) for v in ("TEXMFROOT", "TEXMFLOCAL", "TEXMFSYSVAR", "TEXMFSYSCONFIG", "TEXMFDIST"))
          if d.startswith("/") and os.path.isdir(d)]
TEX_RO += [d for d in os.environ.get("LILIA_TEX_SANDBOX_RO", "").split(":") if d]


def env(wd=None):
    if SANDBOX and wd:
        # As production: the work directory is HOME and the writable TeX cache, nothing else of the user's.
        e = {"PATH": os.environ["PATH"], "HOME": wd, "TEXMFVAR": wd + "/.texmf-var", "TEXMFCONFIG": wd + "/.texmf-config",
             "TEXMFOUTPUT": wd, "LANG": "C.UTF-8"}
    else:
        e = dict(os.environ)
        e["LANG"] = "C.UTF-8"
    e.update({"SOURCE_DATE_EPOCH": "0", "FORCE_SOURCE_DATE": "1"})
    return e


def under(p, d):
    return p == d or p.startswith(d.rstrip("/") + "/")


def wrap(argv, wd, fmt):
    """production's SandboxArguments, then taskset if asked."""
    if SANDBOX:
        b = ["bwrap", "--ro-bind", "/usr", "/usr", "--symlink", "usr/lib", "/lib", "--symlink", "usr/lib64", "/lib64",
             "--symlink", "usr/bin", "/bin", "--symlink", "usr/sbin", "/sbin",
             "--ro-bind-try", "/etc/fonts", "/etc/fonts", "--ro-bind-try", "/etc/texmf", "/etc/texmf",
             "--ro-bind-try", "/var/cache/fontconfig", "/var/cache/fontconfig",
             "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp"]
        bound = set()
        for d in TEX_RO:
            if not under(d, "/usr") and d not in bound:
                bound.add(d); b += ["--ro-bind-try", d, d]
        if fmt and not under(os.path.dirname(fmt), wd) and os.path.dirname(fmt) not in bound:
            b += ["--ro-bind-try", os.path.dirname(fmt), os.path.dirname(fmt)]
        b += ["--bind", wd, wd]
        for d in TEX_RO:
            names = os.path.join(d, "luatex-cache", "generic", "names")
            if os.path.isdir(names):
                os.makedirs(os.path.join(wd, ".texmf-var", "luatex-cache", "generic", "names"), exist_ok=True)
                b += ["--ro-bind", names, os.path.join(wd, ".texmf-var", "luatex-cache", "generic", "names")]
                break
        b += ["--chdir", wd, "--unshare-all", "--die-with-parent", "--new-session", "--cap-drop", "ALL", "--"]
        argv = b + argv
    if CPUS:
        argv = ["taskset", "-c", CPUS] + argv
    return argv


def args(tex, wd, fmt, pipe=False):
    a = [ENGINE, "-no-shell-escape", "-interaction=nonstopmode", "--no-shell-escape"]
    if pipe:
        a.insert(1, "-no-parse-first-line")
    if fmt:
        a.append("-fmt=" + fmt)
    return a + ["-output-directory", wd, tex]


def dump_end(lines):
    """Lilia's DumpEnd (bench.py): the first of these lines before \\begin{document}."""
    for i, l in enumerate(lines):
        t = l.strip()
        if (t.startswith(r"\begin{document}") or t == "% lilia:your-preamble" or t.startswith("% Custom preamble")
                or t == "% Document info" or t.startswith(r"\title") or t.startswith(r"\author") or t.startswith(r"\date")):
            return i if i > 0 and any(x.lstrip().startswith(r"\begin{document}") for x in lines[i:]) else -1
    return -1


def with_end_of_dump(latex):
    lines = latex.split("\n")
    lines.insert(dump_end(lines), r"\csname endofdump\endcsname")
    return "\n".join(lines)


def build_format(latex, out):
    lines = latex.split("\n")
    wd = out + ".build"
    shutil.rmtree(wd, ignore_errors=True)
    os.makedirs(wd)
    open(wd + "/preamble.tex", "w").write("\n".join(lines[:dump_end(lines)]).rstrip() + "\n\\csname endofdump\\endcsname\n")
    t = time.perf_counter()
    r = subprocess.run([ENGINE, "-ini", "-interaction=nonstopmode", "-halt-on-error", "--no-shell-escape",
                        "-jobname=liliafmt", "&" + ENGINE, "mylatexformat.ltx", "preamble.tex"], cwd=wd, env=env(),
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    if r.returncode != 0:
        sys.exit("format build failed: " + open(wd + "/liliafmt.log", errors="replace").read()[-1500:])
    shutil.copy(wd + "/liliafmt.fmt", out + ".fmt")
    shutil.rmtree(wd)
    return out, time.perf_counter() - t


def snap(wd):
    return {e: open(wd + "/document" + e, "rb").read() for e in KEEP if os.path.exists(wd + "/document" + e)}


def restore(wd, kept):
    for e, b in kept.items():
        open(wd + "/document" + e, "wb").write(b)


def needs_rerun(wd):
    p = wd + "/document.log"
    flat = open(p, errors="replace").read().replace("\n", "") if os.path.exists(p) else ""
    return "may have changed" in flat or "Rerun to get" in flat


def clean(wd):
    shutil.rmtree(wd, ignore_errors=True)
    os.makedirs(wd)


def cold_pass(wd, tex, fmt):
    open(wd + "/document.tex", "w").write(tex)
    t = time.perf_counter()
    rc = subprocess.run(wrap(args(wd + "/document.tex", wd, fmt), wd, fmt), cwd=wd, env=env(wd),
                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode
    return time.perf_counter() - t, rc


def split_at_begin(tex):
    """(head, body): head ends with the \\begin{document} line, body is the rest."""
    lines = tex.split("\n")
    i = next(k for k, l in enumerate(lines) if l.lstrip().startswith(r"\begin{document}"))
    return "\n".join(lines[:i + 1]) + "\n", "\n".join(lines[i + 1:])


def warm_pass(wd, tex, fmt, wait=2.0, head_early=True):
    """Start the engine, feed it the head, wait (that is before the request), then time the body.
    head_early=False (a second pass): the head reads the first pass's new .aux at \\begin{document}, so it can't
    run before the request; only the process start and the format load are done early, and the head is timed too."""
    fifo = wd + "/document.tex"
    if os.path.exists(fifo):
        os.remove(fifo)
    os.mkfifo(fifo)
    p = subprocess.Popen(wrap(args(fifo, wd, fmt, pipe=True), wd, fmt), cwd=wd, env=env(wd),
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    head, body = split_at_begin(tex)
    if not head_early:
        time.sleep(wait)                  # the engine is up with its format, waiting for the pipe to open
        t = time.perf_counter()
    f = open(fifo, "w")
    f.write(head)
    f.flush()
    if head_early:
        time.sleep(wait)                  # the engine is up, has read the preamble and run \begin{document}
        t = time.perf_counter()
    f.write(body)
    f.close()
    rc = p.wait(timeout=120)
    took = time.perf_counter() - t
    os.remove(fifo)
    return took, rc


def compile_like_production(wd, tex, fmt, kept, warm):
    """One pass with the kept .aux; a second if the .aux changed or the log asks. Returns (seconds, passes, rc)."""
    clean(wd)
    restore(wd, kept)
    run = warm_pass if warm else cold_pass
    t, rc = run(wd, tex, fmt)
    passes = 1
    if snap(wd) != kept or needs_rerun(wd):
        t2, rc = warm_pass(wd, tex, fmt, head_early=False) if warm else cold_pass(wd, tex, fmt)
        t += t2
        passes = 2
    return t, passes, rc


def candidates(tex):
    lines = tex.split("\n")
    begin = next(k for k, l in enumerate(lines) if l.lstrip().startswith(r"\begin{document}"))
    out = []
    for i in range(begin + 1, len(lines)):
        l = lines[i]
        code = l.split("%")[0]
        s = code.strip()
        if not s or s.startswith("\\") or code.count("{") != code.count("}") or code.count("[") != code.count("]"):
            continue
        for m in re.finditer(r"(?<![\\\w@])[^\W\d_]{4,}(?!\w)", code):
            before = code[:m.start()]
            if before.count("{") == before.count("}") and before.count("$") % 2 == 0:  # not in an argument or maths
                out.append((i, m.start(), m.end()))
    return out


def heading_candidates(tex):
    """For a document with no plain paragraph (E-033 is all headings): words inside \\section{...} titles."""
    out = []
    for i, l in enumerate(tex.split("\n")):
        m = re.match(r"\\(?:sub)*section\*?\{([^{}]*)\}\s*$", l.strip())
        if not m:
            continue
        start = l.index("{") + 1
        w = re.match(r"[A-Za-z][A-Za-z0-9]*", m.group(1))  # the title's first token (E-033: "H12"), not the sweep marker
        if w:
            out.append((i, start + w.start(), start + w.end()))
    return out


def main():
    src = sys.argv[1]
    n = int(sys.argv[2]) if len(sys.argv) > 2 else 5
    name = os.path.splitext(os.path.basename(src))[0]
    base = os.path.join(WORK, f"{name}-{ENGINE}")
    os.makedirs(base, exist_ok=True)
    latex = open(src, encoding="utf-8").read()
    if ENGINE == "pdflatex":
        fmt, fsecs = build_format(latex, base + "/fmt")
        v1 = with_end_of_dump(latex)
    else:
        # LuaLaTeX: no preamble format (a format can't hold Lua state or loaded OpenType fonts), so cold reads the
        # whole preamble every time, and warm reads it before the request.
        fmt, fsecs, v1 = None, 0.0, latex
    wd = base + "/run"                     # one fixed path for every build: the PDF /ID depends on it

    # The previous version, compiled twice: its .aux is what production keeps.
    clean(wd)
    cold_pass(wd, v1, fmt)
    cold_pass(wd, v1, fmt)
    kept = snap(wd)

    rnd = random.Random(f"318-e2-{name}")
    cands = candidates(v1) or heading_candidates(v1)
    rows = []
    for k in range(n):
        line, s, e = rnd.choice(cands)
        lines = v1.split("\n")
        old = lines[line][s:e]
        new = rnd.choice([w for w in WORDS if w.lower() != old.lower()])
        lines[line] = lines[line][:s] + new + lines[line][e:]
        v2 = "\n".join(lines)
        ct, cp, crc = compile_like_production(wd, v2, fmt, kept, warm=False)
        cold_pdf = open(wd + "/document.pdf", "rb").read() if os.path.exists(wd + "/document.pdf") else None
        wt, wp, wrc = compile_like_production(wd, v2, fmt, kept, warm=True)
        warm_pdf = open(wd + "/document.pdf", "rb").read() if os.path.exists(wd + "/document.pdf") else None
        rows.append({"edit": k, "line": line + 1, "old": old, "new": new, "cold": ct, "cold_passes": cp, "cold_rc": crc,
                     "warm": wt, "warm_passes": wp, "warm_rc": wrc,
                     "identical": cold_pdf is not None and cold_pdf == warm_pdf, "pdf_bytes": len(cold_pdf or b"")})
        print(json.dumps(rows[-1]), flush=True)
    summary = {"case": name, "engine": ENGINE, "format_build_s": round(fsecs, 3), "edits": n,
               "cold_median": round(statistics.median(r["cold"] for r in rows), 3),
               "warm_median": round(statistics.median(r["warm"] for r in rows), 3),
               "warm_vs_cold": round(statistics.median(r["warm"] for r in rows) / statistics.median(r["cold"] for r in rows) - 1, 3),
               "sandbox": SANDBOX, "cpus": CPUS,
               "identical": sum(r["identical"] for r in rows),
               "second_pass": sum(r["cold_passes"] > 1 for r in rows)}
    print("SUMMARY " + json.dumps(summary), flush=True)


if __name__ == "__main__":
    main()
