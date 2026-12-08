#!/usr/bin/env python3
"""#318 proof (8 Dec 2026, Omar): how long a refill takes, and what a waiting engine costs in memory.

A refill is the time from starting an engine (in its folder, in production's bwrap sandbox, with the pass's arguments
and -no-parse-first-line) to the moment it waits on its pipe with the format loaded: a writer's non-blocking open of
the pipe succeeds only once the engine has opened it for reading, which web2c does after loading the format. Memory is
the PSS (shared pages split between the processes sharing them) and RSS of the engine and its sandbox, read while it
waits.

Usage: refill-bench.py <case.tex> <n> pdflatex|lualatex
  E2_SANDBOX=1 for production's sandbox, LILIA_TEX_SANDBOX_RO=<TeX Live root>, and e2a.py on PYTHONPATH (the E2
  research harness: ../tex-e2/ beside this folder, or research-corpus/e2 on the dev machine).
"""
import errno, json, os, shutil, statistics, subprocess, sys, time

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tex-e2"))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import e2a  # noqa: E402


def descendants(pid):
    kids = {}
    for d in os.listdir("/proc"):
        if d.isdigit():
            try:
                ppid = int(open(f"/proc/{d}/stat").read().rsplit(")", 1)[1].split()[1])
                kids.setdefault(ppid, []).append(int(d))
            except (OSError, IndexError, ValueError):
                pass
    out, todo = [], [pid]
    while todo:
        p = todo.pop()
        out.append(p)
        todo += kids.get(p, [])
    return out


def memory(pid):
    pss = rss = 0
    for p in descendants(pid):
        try:
            for line in open(f"/proc/{p}/smaps_rollup"):
                if line.startswith("Pss:"):
                    pss += int(line.split()[1])
                elif line.startswith("Rss:"):
                    rss += int(line.split()[1])
        except OSError:
            pass
    return pss / 1024, rss / 1024


def refill(base, fmt):
    d = f"{base}/slot-{time.monotonic_ns()}"
    os.makedirs(d)
    fifo = d + "/document.tex"
    os.mkfifo(fifo)
    t = time.perf_counter()
    p = subprocess.Popen(e2a.wrap(e2a.args(fifo, d, fmt, pipe=True), d, fmt), cwd=d, env=e2a.env(d),
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    fd = None
    while time.perf_counter() - t < 30 and p.poll() is None:
        try:
            fd = os.open(fifo, os.O_WRONLY | os.O_NONBLOCK)
            break
        except OSError as e:
            if e.errno != errno.ENXIO:
                raise
            time.sleep(0.002)
    took = time.perf_counter() - t
    pss, rss = memory(p.pid)
    if fd is not None:
        os.close(fd)        # EOF: the engine stops ("no legal \end found")
    try:
        p.wait(timeout=10)
    except subprocess.TimeoutExpired:
        p.kill()
        p.wait()
    shutil.rmtree(d, ignore_errors=True)
    return took if fd is not None else None, pss, rss


def main():
    src, n = sys.argv[1], int(sys.argv[2])
    name = os.path.splitext(os.path.basename(src))[0]
    if name == "main":
        name = os.path.basename(os.path.dirname(os.path.abspath(src)))
    base = os.path.join(e2a.WORK, f"{name}-{e2a.ENGINE}-refill")
    shutil.rmtree(base, ignore_errors=True)
    os.makedirs(base)
    fmt = None
    if e2a.ENGINE == "pdflatex":
        fmt, _ = e2a.build_format(open(src, encoding="utf-8").read(), base + "/fmt")
    rows = [refill(base, fmt) for _ in range(n)]
    ok = [r for r in rows if r[0] is not None]
    s = {"case": name, "engine": e2a.ENGINE, "format": fmt is not None, "n": n, "ready": len(ok),
         "refill_median": round(statistics.median(r[0] for r in ok), 3) if ok else None,
         "refill_max": round(max(r[0] for r in ok), 3) if ok else None,
         "pss_mb": round(statistics.median(r[1] for r in ok), 1) if ok else None,
         "rss_mb": round(statistics.median(r[2] for r in ok), 1) if ok else None,
         "sandbox": e2a.SANDBOX}
    print(json.dumps(s), flush=True)
    shutil.rmtree(base, ignore_errors=True)


if __name__ == "__main__":
    main()
