#!/usr/bin/env python3
"""#318 E1 (8 Dec 2026, Omar): do page breaks line up again after an edit? (Zayd's ask 2.)

For every edit in an e1.py run: did the edited paragraph keep its number of lines, how many pages changed, and on
which pages the first line moved (a moved first line means the break before that page moved).

Usage: reflow.py <out.jsonl> [--detail name:k ...]   (reads the traces e1.py left in its out folder)
"""
import collections, json, os, sys

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.environ.get("E1_OUT", os.path.join(HERE, "out"))


def load(name):
    return json.load(open(os.path.join(OUT, name + ".json")))


def edit(name, k, base):
    b = load(f"{name}__e{k}")
    changed = [i for i, (x, y) in enumerate(zip(base["paras"], b["paras"])) if x["before"] != y["before"]]
    if len(base["paras"]) == len(b["paras"]):
        delta = [len(b["paras"][i]["lines"]) - len(base["paras"][i]["lines"]) for i in changed]
    else:
        delta = None
    pa, pb = base["pages"], b["pages"]
    moved = [i + 1 for i in range(min(len(pa), len(pb))) if pa[i]["lines"][:1] != pb[i]["lines"][:1]]
    return changed, delta, moved, b


def main():
    rows = [json.loads(l) for l in open(sys.argv[1])]
    detail = {tuple(a.split(":")) for a in sys.argv[2:] if ":" in a}
    stat = collections.Counter()
    for r in rows:
        if not r.get("compiles") or not r.get("m3"):
            continue
        base = load(r["name"] + "__rec")
        for k, e in enumerate(r["m3"]):
            if "error" in e:
                continue
            changed, delta, moved, b = edit(r["name"], k, base)
            kind = "same lines" if delta is not None and all(d == 0 for d in delta) else "line count changed"
            stat[(kind, e["changed_pages"], "breaks moved" if moved else "breaks in place")] += 1
            if kind != "same lines" or (r["name"], str(k)) in detail:
                print(f"{r['name']} e{k}: paragraphs {changed} lines {delta}; pages changed {e['changed_pages']} of "
                      f"{len(base['pages'])}; first line moved on pages {moved}")
    print()
    print("| Edited paragraph | Pages changed | Breaks after it | Edits |")
    print("|---|---|---|---|")
    for (kind, pages, breaks), n in sorted(stat.items()):
        print(f"| {kind} | {pages} | {breaks} | {n} |")


if __name__ == "__main__":
    main()
