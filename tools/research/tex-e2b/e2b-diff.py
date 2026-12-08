#!/usr/bin/env python3
"""#318 E2b step 1 (8 Dec 2026, Omar): after an edit, how does the engine's state at each later checkpoint line differ
from the old run's state at the same line?

The main line (patched pdfTeX) compiles v1 and lays checkpoints. For a one-word edit at line L: every checkpoint after
L is asked to dump its writable memory (old-<n>). Then they're killed, the newest checkpoint before L resumes with v2
and lays fresh checkpoints at the same lines, and those dump too (new-<n>). Both sets descend from one process, so the
same address means the same variable. Differences are mapped to pdfTeX's globals (the unstripped build's symbols) and,
inside the big arrays (mem, eqtb, ...), to the array and the word index.

Usage: e2b-diff.py <case.tex> [edits=3] [pdflatex]   (pdfTeX only for now)
"""
import bisect, collections, json, os, random, struct, subprocess, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tex-e2"))  # e2a, e2c
import e2a  # noqa: E402
import e2c  # noqa: E402

DEBUG = os.path.join(os.path.dirname(os.path.abspath(__file__)), "pdftex.debug")


def symbols():
    out = subprocess.run(["nm", "-S", "--defined-only", DEBUG], capture_output=True, text=True).stdout
    syms = []
    for l in out.split("\n"):
        p = l.split()
        if len(p) == 4 and p[2] in "bBdD":
            syms.append((int(p[0], 16), int(p[1], 16), p[3]))
    syms.sort()
    return syms


def load(path):
    pages = {}
    with open(path, "rb") as f:
        while True:
            h = f.read(8)
            if len(h) < 8:
                break
            pages[struct.unpack("<Q", h)[0]] = f.read(4096)
    maps = []
    for l in open(path + ".maps"):
        p = l.split()
        a, b = (int(x, 16) for x in p[0].split("-"))
        maps.append((a, b, p[1], int(p[2], 16), p[5] if len(p) > 5 else ""))
    return pages, maps


def word(pages, addr, n=8):
    pg = addr & ~4095
    b = pages.get(pg, bytes(4096))[addr - pg: addr - pg + n]
    return int.from_bytes(b, "little")


def ckdump(ck, line, path):
    ack = ck.dir + f"/dack-{os.getpid()}"
    if os.path.exists(ack):
        os.remove(ack)
    os.mkfifo(ack)
    with open(ck.dir + f"/{line}.ctl", "w") as c:
        c.write(f"D {path}\t{ack}\n")
    with open(ack) as a:
        rc = int(a.read().strip() or 255)
    os.remove(ack)
    return rc


ARRAYS = ["zmem", "zeqtb", "hash", "strpool", "strstart", "fontinfo", "savestack", "objtab", "pdfbuf", "pdfmem",
          "inputstack", "nest", "trickbuf", "buffer", "pdfosbuf", "destnames", "pdfcharused", "fontglue", "xeqlevel",
          "zzzaa", "zzzab"]


def compare(oldp, newp, syms):
    po, mo = load(oldp)
    pn, mn = load(newp)
    base = min(a for a, b, perm, off, name in mo if name.endswith("/pdftex") and off == 0)
    exe = [(a, b) for a, b, perm, off, name in mo if name.endswith("/pdftex")]
    names = {a: name for a, b, perm, off, name in mo}
    addrs = [base + s[0] for s in syms]
    # Global pointers that point into the heap or anonymous mappings: the arrays.
    ptrs = []
    for v, size, name in syms:
        if size == 8:
            p = word(po, base + v)
            if p and not any(a <= p < b for a, b in exe):
                ptrs.append((p, name))
    ptrs.sort()
    pkeys = [p for p, _ in ptrs]
    res = collections.Counter()
    detail = collections.defaultdict(list)
    for pg in sorted(set(po) | set(pn)):
        a, b = po.get(pg, bytes(4096)), pn.get(pg, bytes(4096))
        if a == b:
            continue
        mapping = next(((x, y, nm) for x, y, perm, off, nm in mo if x <= pg < y), (0, 0, "?"))
        for i in range(4096):
            if a[i] == b[i]:
                continue
            addr = pg + i
            if any(x <= addr < y for x, y in exe):
                k = bisect.bisect_right(addrs, addr) - 1
                v, size, name = syms[k] if k >= 0 else (0, 0, "?")
                key = name if base + v <= addr < base + v + max(size, 1) else f"exe+{addr - base:#x}"
            else:
                k = bisect.bisect_right(pkeys, addr) - 1
                if k >= 0 and mapping[0] <= ptrs[k][0] <= addr:
                    key = ptrs[k][1]
                    off = addr - ptrs[k][0]
                    if len(detail[key]) < 4000:
                        detail[key].append(off)
                else:
                    key = f"map {mapping[2] or 'anon'}"
            res[key] += 1
    info = {"lomemmax": [word(po, base + v, 4) for v, s, n in syms if n == "lomemmax"],
            "himemmin": [word(po, base + v, 4) for v, s, n in syms if n == "himemmin"]}
    info["new_lomemmax"] = [word(pn, base + v, 4) for v, s, n in syms if n == "lomemmax"]
    info["new_himemmin"] = [word(pn, base + v, 4) for v, s, n in syms if n == "himemmin"]
    info["pdfgone"] = [word(po, base + v) for v, s, n in syms if n == "pdfgone"] + \
                      [word(pn, base + v) for v, s, n in syms if n == "pdfgone"]
    return res, detail, info


def summarize_detail(detail):
    out = {}
    for key, offs in detail.items():
        if key == "zmem":
            words = sorted(set(o // 8 for o in offs))
            out[key] = {"words": len(words), "first": words[:8], "last": words[-4:]}
        else:
            out[key] = {"bytes_seen": len(offs), "first_off": offs[:6]}
    return out


def main():
    src = sys.argv[1]
    n = int(sys.argv[2]) if len(sys.argv) > 2 else 3
    name = os.path.splitext(os.path.basename(src))[0]
    base = os.path.join(e2a.WORK, f"{name}-e2b")
    os.makedirs(base, exist_ok=True)
    latex = open(src, encoding="utf-8").read()
    pfmt, _ = e2c.build_format_with(e2c.BIN, latex, base + "/pfmt")
    v1 = e2a.with_end_of_dump(latex)
    wd = base + "/run"
    lines1 = v1.split("\n")
    begin = next(k for k, l in enumerate(lines1) if l.lstrip().startswith(r"\begin{document}")) + 1
    end = max(k for k, l in enumerate(lines1) if l.lstrip().startswith(r"\end{document}")) + 1
    every = max(1, (end - begin) // e2c.SPREAD)
    syms = symbols()
    dumps = base + "/dumps"
    os.makedirs(dumps, exist_ok=True)
    rnd = random.Random(f"318-e2b-{name}")
    cands = e2a.candidates(v1)
    picks = sorted(rnd.sample(cands, n), key=lambda c: c[0])
    if os.environ.get("E2B_ONLY"):
        picks = [picks[int(os.environ["E2B_ONLY"])]]
    for (line, s0, e0) in picks:
        e2a.clean(wd)
        e2a.cold_pass(wd, v1, None)            # kept files from the stock engine, like production
        e2a.cold_pass(wd, v1, None)
        kept = e2a.snap(wd)
        ck = e2c.Checkpoints(base + "/ck")
        e2c.reset(wd, kept, v1)
        subprocess.run(e2a.wrap(e2a.args(wd + "/document.tex", wd, pfmt), wd, pfmt), cwd=wd,
                       env=e2c.patched_env(wd, ck.dir, wd + "/document.tex", begin, end, every),
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        ck.collect(0, "v1")
        L = line + 1
        ls = v1.split("\n")
        old = ls[line][s0:e0]
        new = rnd.choice([w for w in e2a.WORDS if w.lower() != old.lower()])
        ls[line] = ls[line][:s0] + new + ls[line][e0:]
        v2 = "\n".join(ls)
        at = max(l for l in ck.live if l <= L)
        after = sorted(l for l in ck.live if l > L)
        later = sorted(set(after[:6] + after[-1:]))      # the next six, and \end{document}
        for l in later:
            ckdump(ck, l, f"{dumps}/old-{l}")
        ck.kill_after(at)
        e2c.reset(wd, kept, v2)
        took, rc = ck.resume(at, wd, True)
        ck.collect(at, "v2")
        for l in later:
            if l in ck.live:
                ckdump(ck, l, f"{dumps}/new-{l}")
        ck.stop()
        print(json.dumps({"edit_line": L, "pos": round((L - begin) / (end - begin), 3), "from": at, "old": old,
                          "new": new, "resume_rc": rc, "checkpoints_after": len(later)}), flush=True)
        for l in later:
            if not os.path.exists(f"{dumps}/new-{l}"):
                continue
            res, detail, info = compare(f"{dumps}/old-{l}", f"{dumps}/new-{l}", syms)
            top = {k: v for k, v in res.most_common(25)}
            print(json.dumps({"line": l, "differing_bytes": sum(res.values()), "by": top,
                              "detail": summarize_detail(detail), "info": info}), flush=True)
            if not os.environ.get("E2B_KEEPDUMPS"):
                os.remove(f"{dumps}/old-{l}")
                os.remove(f"{dumps}/new-{l}")


if __name__ == "__main__":
    main()
