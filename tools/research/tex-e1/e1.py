#!/usr/bin/env python3
"""#318 E1 harness (8 Dec 2026, Omar). For each .tex file in the given folders:

M1 passive: build without and with recorder.lua (LuaLaTeX, two passes, same folder path, SOURCE_DATE_EPOCH=0,
   FORCE_SOURCE_DATE=1) and compare the PDFs byte for byte.
M2 cost: the second pass's wall time with and without the recorder, and the recorder's split of it into start,
   preamble, \\begin{document}, body and end.
M3 locality: 5 seeded one-word edits in body paragraphs; per edit, the paragraphs whose hlist changed, the pages whose
   box changed, the first and last changed page, and the share of pages unchanged.
M4 key soundness: over every run, a paragraph key (hlist hash + settings hash) must always give the same lines hash.

Usage: e1.py <out.jsonl> <folder or @list> ...   (runs files in parallel; writes one JSON line per file)
"""
import concurrent.futures as cf, json, os, random, re, statistics, subprocess, sys

HERE = os.path.dirname(os.path.abspath(__file__))
RUN1 = os.path.join(HERE, "run1.sh")
WORK = os.environ.get("E1_WORK", "/tmp/e1w")  # one build folder per file; its path stays fixed so the PDF /ID matches
OUT = os.environ.get("E1_OUT", os.path.join(HERE, "out"))
WORDS = ["significantly", "a", "example", "notwithstanding", "data", "remarkably", "it"]
SKIP_ENVS = re.compile(r"\\begin\{(equation|align|gather|multline|eqnarray|verbatim|lstlisting|minted|tabular|tikzpicture|"
                       r"array|displaymath|math|figure|table|filecontents|comment|frame)\*?\}")


def build(src, srcdir, mode, tag, workdir):
    out = os.path.join(OUT, tag)
    subprocess.run([RUN1, workdir, src, srcdir, mode, out], check=False)
    rc, pass1, pass2 = (open(out + ".rc").read().split() + ["", "", ""])[:3]
    trace = json.load(open(out + ".json")) if os.path.exists(out + ".json") else None
    pdf = open(out + ".pdf", "rb").read() if os.path.exists(out + ".pdf") else None
    return {"rc": int(rc or 1), "pass2": float(pass2 or 0), "trace": trace, "pdf": pdf}


def split(trace, wall):
    m = dict(trace["marks"])
    get = lambda k, d: m.get(k, d)
    end = get("stop_run", 0)
    return {
        "start": max(wall - end, 0),  # process start, format load and what follows stop_run
        "preamble": get("begindocument", end) - get("load", 0),
        "begindocument": get("body", end) - get("begindocument", end),
        "body": get("enddocument", end) - get("body", end),
        "end": end - get("enddocument", end),
    }


def body_candidates(source, trace):
    """Doc lines that belong to a top-level paragraph after \\begin{document}, with a plain word on them."""
    lines = source.split("\n")
    try:
        begin = next(i for i, l in enumerate(lines) if "\\begin{document}" in l)
    except StopIteration:
        return []
    para_lines = set()
    for p in trace["paras"]:
        if p.get("group") not in ("", None):
            continue
        for ln in trace["lines"][p["from"] - 1:p["to"]]:
            if ln[0].endswith("doc.tex"):
                para_lines.add(ln[1])
    skip, cands = 0, []
    for i, l in enumerate(lines[begin + 1:], start=begin + 2):
        s = l.strip()
        if SKIP_ENVS.search(s): skip += 1
        if re.search(r"\\end\{(equation|align|gather|multline|eqnarray|verbatim|lstlisting|minted|tabular|tikzpicture|"
                     r"array|displaymath|math|figure|table|filecontents|comment|frame)\*?\}", s): skip = max(skip - 1, 0); continue
        if skip or not s or s.startswith(("%", "\\")) or "$" in s or "\\verb" in s or i not in para_lines:
            continue
        code = l.split("%")[0]
        if code.count("]") > code.count("[") or code.count("}") > code.count("{"):  # closes an argument opened above
            continue
        for m in re.finditer(r"(?<![\\A-Za-z@])[A-Za-z]{4,}(?![A-Za-z])", l.split("%")[0]):
            before = l[:m.start()]
            if before.count("{") != before.count("}") or before.count("[") != before.count("]"):  # in an argument or option
                continue
            cands.append((i, m.start(), m.end()))
    return cands


def compare(a, b):
    pa, pb = a["paras"], b["paras"]
    if len(pa) == len(pb):
        changed_paras = sum(1 for x, y in zip(pa, pb) if x["before"] != y["before"] or x["settings"] != y["settings"])
    else:
        import difflib
        sm = difflib.SequenceMatcher(a=[x["before"] for x in pa], b=[y["before"] for y in pb], autojunk=False)
        changed_paras = max(len(pa), len(pb)) - sum(bl.size for bl in sm.get_matching_blocks())
    ga, gb = [p["box"] for p in a["pages"]], [p["box"] for p in b["pages"]]
    n = max(len(ga), len(gb))
    diff = [i + 1 for i in range(n) if i >= len(ga) or i >= len(gb) or ga[i] != gb[i]]
    return {"paras": len(pb), "changed_paras": changed_paras, "pages": n, "changed_pages": len(diff),
            "first": diff[0] if diff else None, "last": diff[-1] if diff else None,
            "unchanged_share": (n - len(diff)) / n if n else 1.0}


def one(path):
    name = os.path.splitext(os.path.basename(path))[0]
    srcdir = os.path.dirname(path)
    work = os.path.join(WORK, name)
    r = {"file": path, "name": name}
    plain = build(path, srcdir, "plain", name + "__plain", work)
    rec = build(path, srcdir, "rec", name + "__rec", work)
    r["compiles"] = plain["rc"] == 0 and plain["pdf"] is not None
    if not r["compiles"]:
        return r
    r["rec_rc"] = rec["rc"]
    r["m1_identical"] = rec["rc"] == 0 and plain["pdf"] == rec["pdf"]
    r["m2"] = {"plain": plain["pass2"], "rec": rec["pass2"],
               "overhead": rec["pass2"] / plain["pass2"] - 1 if plain["pass2"] else None,
               "split": split(rec["trace"], rec["pass2"]) if rec["trace"] else None}
    if not rec["trace"]:
        r["error"] = "no trace"
        return r
    t0 = rec["trace"]
    r["rec_errors"] = (t0.get("errors") or {}).get("count", 0)
    r["rec_error_first"] = (t0.get("errors") or {}).get("first", [])
    keys = [(p["before"], p["settings"], p.get("context"), p["after"], p["lines"]) for p in t0["paras"] if p.get("before")]
    source = open(path, encoding="utf-8", errors="surrogateescape").read()
    cands = body_candidates(source, t0)
    rnd = random.Random(f"318-{name}")
    edits = []
    for k in range(5 if cands else 0):
        line, s, e = rnd.choice(cands)
        lines = source.split("\n")
        old = lines[line - 1][s:e]
        new = rnd.choice([w for w in WORDS if w.lower() != old.lower()])
        lines[line - 1] = lines[line - 1][:s] + new + lines[line - 1][e:]
        edited = os.path.join(OUT, f"{name}__e{k}.tex")
        with open(edited, "w", encoding="utf-8", errors="surrogateescape") as f:
            f.write("\n".join(lines))
        b = build(edited, srcdir, "rec", f"{name}__e{k}", work)
        if b["rc"] != 0 or not b["trace"]:
            edits.append({"line": line, "old": old, "new": new, "error": "edited build failed"})
            continue
        r["rec_errors"] += (b["trace"].get("errors") or {}).get("count", 0)
        c = compare(t0, b["trace"])
        c.update({"line": line, "old": old, "new": new})
        edits.append(c)
        keys += [(p["before"], p["settings"], p.get("context"), p["after"], p["lines"]) for p in b["trace"]["paras"] if p.get("before")]
    r["m3"] = edits
    r["pages"] = len(t0["pages"])
    r["paras"] = len(t0["paras"])
    r["keys"] = keys
    return r


def main():
    out, sources = sys.argv[1], sys.argv[2:]
    files = []
    for s in sources:
        if s.startswith("@"):
            files += [l.strip() for l in open(s[1:]) if l.strip()]
        else:
            files += sorted(os.path.join(s, f) for f in os.listdir(s) if f.endswith(".tex"))
    os.makedirs(OUT, exist_ok=True)
    with cf.ThreadPoolExecutor(max_workers=int(os.environ.get("E1_JOBS", "6"))) as ex, open(out, "w") as f:
        for r in ex.map(one, files):
            f.write(json.dumps(r) + "\n")
            f.flush()
            print(r["name"], "compiles" if r.get("compiles") else "fails", r.get("m1_identical"), len(r.get("m3", [])), flush=True)


if __name__ == "__main__":
    main()
