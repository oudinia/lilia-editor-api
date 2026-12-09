#!/usr/bin/env python3
"""How often Lilia documents share a preamble (#318, Zayd #318's review of #790, 9 Dec 2026).

"Preamble ahead keyed by the preamble's hash": an engine that has read a preamble up to just before
\\begin{document} is in the same state for every document with that preamble, so one waiting engine could
serve all of them. Lilia's preamble ends with a few lines that are the document's own (\\title, \\author,
\\date and an \\AtBeginDocument hook carrying pdftitle), so the raw preamble is unique per document. This
script splits each preamble into
  head: everything before that tail (what a waiting engine would read ahead), and
  tail: the document's own lines, sent with the body (still before \\begin{document}, so TeX's state is
        the same as in a cold run),
and counts distinct heads, the documents the top 4 heads cover, and what each head needs (engine, file reads).

Input: .tex files, folders of them, or the JSON the preview endpoint returns ({"content": "..."}).
    preamble-heads.py FILE_OR_DIR... [--json]
Read-only: it never compiles or writes anything.
"""
import hashlib
import json
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

BEGIN = re.compile(r"^\\begin\{document\}", re.M)
# The first line of the document's own tail (LaTeXExportService's front matter).
TAIL = re.compile(r"^\\AtBeginDocument\{\\ifdefined\\hypersetup\\hypersetup\{pdftitle", re.M)
TAIL_FALLBACK = re.compile(r"^\\title\{", re.M)
# Commands in a head that read a file outside the TeX tree (the head's text would not be the whole key).
READS = re.compile(r"\\(input|include|InputIfFileExists|addbibresource|bibliography|openin|includegraphics)\b"
                   r"|\\directlua|\\luaexec")
LUA = re.compile(r"\\usepackage(\[[^\]]*\])?\{fontspec\}|\\setmainfont|% This document's language needs lualatex")


def texts(args):
    for a in args:
        p = Path(a)
        files = sorted(p.rglob("*")) if p.is_dir() else [p]
        for f in files:
            if f.suffix == ".tex":
                yield f.name, f.read_text(encoding="utf-8", errors="replace")
            elif f.suffix == ".json":
                try:
                    content = json.loads(f.read_text(encoding="utf-8")).get("content")
                except (ValueError, AttributeError):
                    continue
                if content:
                    yield f.name, content


def split(tex):
    b = BEGIN.search(tex)
    if not b:
        return None
    pre = tex[: b.start()]
    t = TAIL.search(pre) or TAIL_FALLBACK.search(pre)
    head = pre[: t.start()] if t else pre
    return head, pre[len(head):], t is not None


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    rows = []
    for name, tex in texts(args):
        s = split(tex)
        if s is None:
            continue
        head, tail, found = s
        rows.append({
            "name": name,
            "head": hashlib.sha256(head.encode()).hexdigest()[:12],
            "raw": hashlib.sha256((head + tail).encode()).hexdigest()[:12],
            "head_lines": head.count("\n"),
            "tail_lines": tail.count("\n"),
            "tail_found": found,
            "lua": bool(LUA.search(head)),
            "reads": sorted({m.group(0) for m in READS.finditer(head)}),
        })
    if "--json" in sys.argv:
        print(json.dumps(rows, indent=1))
        return
    n = len(rows)
    if not n:
        print("no documents with \\begin{document}")
        return
    heads = Counter(r["head"] for r in rows)
    raws = Counter(r["raw"] for r in rows)
    names = defaultdict(list)
    for r in rows:
        names[r["head"]].append(r["name"])
    top4 = sum(c for _, c in heads.most_common(4))
    print(f"documents: {n}")
    print(f"distinct raw preambles (head + tail): {len(raws)}")
    print(f"distinct heads: {len(heads)}; the top 4 cover {top4}/{n} ({100 * top4 / n:.0f}%)")
    print(f"tail found: {sum(r['tail_found'] for r in rows)}/{n}; heads that read files outside the TeX tree: "
          f"{sum(bool(r['reads']) for r in rows)}")
    print()
    print("| head | docs | engine | lines | reads | examples |")
    print("|---|---|---|---|---|---|")
    first = {r["head"]: r for r in rows}
    for h, c in heads.most_common():
        r = first[h]
        print(f"| {h} | {c} | {'lualatex' if r['lua'] else 'pdflatex'} | {r['head_lines']} | "
              f"{', '.join(r['reads']) or '-'} | {', '.join(names[h][:3])} |")


if __name__ == "__main__":
    main()
