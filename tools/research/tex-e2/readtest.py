#!/usr/bin/env python3
"""A file kept open across checkpoints (Zayd, 8 Dec 13:05): readtest.py <dir> writes <dir>/data.txt (240 lines, 30 KB,
more than one 4 KB stdio buffer) and <dir>/readtest/readtest.tex, which opens it with \\openin after \\begin{document}
and \\reads one line per paragraph, 200 paragraphs. A checkpoint between two \\reads finds the read stream's buffer half
used and its descriptor ahead of it. Then: ckdiff.py <dir>/readtest/readtest.tex pdflatex|lualatex. On 8 Dec every
resume was byte-identical on both engines (6 checkpoints each)."""
import os, sys
d = os.path.abspath(sys.argv[1])
os.makedirs(d + "/readtest", exist_ok=True)
open(d + "/data.txt", "w").write("".join(
    f"Line {i:03d} " + "lorem ipsum dolor sit amet " * 4 + f"end {i:03d}\n" for i in range(240)))
body = "\n\n".join(f"Paragraph {i}: \\read\\datafile to\\x \\x" for i in range(200))
open(d + "/readtest/readtest.tex", "w").write(
    "\\documentclass{article}\n\\usepackage[T1]{fontenc}\n\\newread\\datafile\n\\begin{document}\n"
    f"\\openin\\datafile={d}/data.txt\n" + body + "\n\n\\end{document}\n")
print(d + "/readtest/readtest.tex")
