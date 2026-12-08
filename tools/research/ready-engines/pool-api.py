#!/usr/bin/env python3
"""#318 deliverable: time compiles through a running API (the engine-pool branch on 127.0.0.1:5099, dev machine only).
POST /api/latex/render (pdflatex, the document path: CompileLatexAsync, preamble format, passes) for seeded one-word
edits of a case. Usage: pool-api.py <case.tex> <label> [edits=6]"""
import json, random, sys, time, urllib.request, os, statistics
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tex-e2"))  # e2a.py (#787)
import e2a  # noqa: E402

URL = "http://127.0.0.1:5099/api/latex/render"
H = {"Content-Type": "application/json", "X-Development-User-Id": "pool-bench",
     "X-Development-User-Email": "pool-bench@dev.liliaeditor.com"}


def render(tex):
    req = urllib.request.Request(URL, json.dumps({"latex": tex, "format": "pdf", "timeout": 60}).encode(), H)
    t = time.perf_counter()
    with urllib.request.urlopen(req, timeout=120) as r:
        body = r.read()
    return time.perf_counter() - t, body


src, label = sys.argv[1], sys.argv[2]
n = int(sys.argv[3]) if len(sys.argv) > 3 else 6
tex = open(src, encoding="utf-8").read()
render(tex)                  # starts the preamble format's build
time.sleep(20)
render(tex.replace("\\begin{document}", "\\begin{document}\n%warm", 1))   # with the format; starts the ready engines
time.sleep(4)
rnd = random.Random("318-pool-api")
times, prev = [], tex
for k in range(n):
    line, s0, e0 = rnd.choice(e2a.candidates(prev))
    ls = prev.split("\n")
    ls[line] = ls[line][:s0] + rnd.choice(e2a.WORDS) + ls[line][e0:]
    prev = "\n".join(ls)
    t, body = render(prev)
    ok = body[:5] == b"%PDF-"
    times.append(t)
    print(json.dumps({"label": label, "edit": k, "seconds": round(t, 3), "pdf": ok, "bytes": len(body)}), flush=True)
    time.sleep(2)            # an author's pause: the engine behind is ready by the next compile
print("SUMMARY " + json.dumps({"label": label, "case": os.path.basename(src), "median": round(statistics.median(times), 3)}))
