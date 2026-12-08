# Engines started ahead (#318 deliverable, 8 Dec 2026)

The measurements behind `ReadyEngines` (`src/Lilia.Engines/TexSafety/ReadyEngines.cs`). Dev machine, production's
bwrap sandbox arguments, stock TeX Live 2026. Each case: 5 seeded one-word edits, compiled the way production
compiles (preamble format for pdflatex, kept `.aux`, a second pass when needed). Every PDF was compared byte for byte
with an on-demand compile in the same folder (pdfTeX's /ID holds the output path).

| Case | Engine | Today (median) | Engines started ahead | Also the preamble ahead (not built) | Identical |
|---|---|---|---|---|---|
| C-003 (short paper) | pdfLaTeX | 0.728 s | **0.391 s (−46%)** | 0.285 s (−61%) | 15/15 |
| C-003 | LuaLaTeX | 2.143 s | **1.576 s (−27%)** | 0.272 s (−87%) | 15/15 |
| E-033 (300 headings, 2 passes) | pdfLaTeX | 3.006 s | **2.555 s (−15%)** | 2.415 s (−20%) | 15/15 |
| E-033 | LuaLaTeX | 5.175 s | **4.621 s (−11%)** | 3.401 s (−34%) | 15/15 |
| F-040 (fontspec) | LuaLaTeX | 2.225 s | **1.827 s (−18%)** | 0.418 s (−81%) | 15/15 |

Through the API itself (this branch on 127.0.0.1:5099, `POST /api/latex/render`, C-003, two passes, 6 edits):
**1.327 s with `LILIA_READY_ENGINES` off, 0.740 s on (−44%)**, both passes served by engines started ahead.

Memory: a waiting engine holds about 49 MB (pdfLaTeX with a preamble format) or 73 MB (LuaLaTeX). At the defaults
(2 per format, 4 formats) that is at most about 0.4–0.6 GB.

"Also the preamble ahead" feeds the open document's preamble (with its kept `.aux`) before the request. It is what
LuaLaTeX needs (its fonts load in the preamble, and production builds no LuaLaTeX format), but it needs one engine per
open document, so it isn't built: it's for Zayd and Oussama to decide.

Rerun: `pool-bench.py <case.tex> 5 pdflatex|lualatex` (needs `../tex-e2/e2a.py` from #787; `E2_SANDBOX=1`), and
`pool-api.py <case.tex> <label>` against an API on 5099.
