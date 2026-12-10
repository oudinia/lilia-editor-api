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

## The proof Zayd asked for (8 Dec 2026, evening)

Zayd's list for the warm engine: every PDF the same as the on-demand path on real files, the engine EngineDetector
picks, pool memory, refill time, two compiles at once, and whether XeLaTeX works. Measured through the render service
itself (`LaTeXRenderService`, the export's tolerant compile, the compile's files copied in), in production's sandbox,
on this machine. The test is `tests/Lilia.Api.Tests/Engines/TexSafety/ReadyEnginesProofTests.cs` (it does nothing
unless asked); `proof-run.sh <out-dir>` runs it and `proof-compare.py` reads the result.

**How each file is compiled, in both runs the same way:** a first compile (it starts the preamble format), the format
built, a second (it starts the engines for that format), a 1.5 s pause, then the measured compile. With the engines on,
the measured compile's passes go to engines started ahead; off, to engines started on demand, as production today.

**What "the same PDF" means:** the two PDFs compared after inflating their streams, without what changes between any
two compiles in production already: the `/ID` (made from the output folder, random per compile), the dates (in the
`/Info` dictionary and the XMP packet, with hyperxmp's instance id made from the clock), and the lengths and byte
offsets a date's compressed size moves. Everything else, page content, fonts and every object, byte for byte. Two runs
with the engines off are compared the same way, as the baseline.

### Results (dev machine, 8 Dec 2026; raw rows in `results/`)

**Every PDF, real files.** 201 file and engine pairs: Lilia's exports C-003, E-033, F-038 and F-040 (each with the
engine EngineDetector picks, and with LuaLaTeX), and every `.tex` in the test fixtures' `latex-corpus`, `tester-files`
and `tikz-corpus`.

| Engine | Runs | With a PDF | Off = off (baseline) | On = off | Served ahead | Median off → on | 90th percentile off → on |
|---|---|---|---|---|---|---|---|
| pdfLaTeX | 188 | 180 | 188/188 | **188/188** | 187 files, 376 passes | 0.867 s → **0.369 s** | 1.137 s → 0.587 s |
| LuaLaTeX | 10 | 7 | 10/10 | 9/10, then **10/10** (below) | 9 files, 18 passes | 5.875 s → 4.780 s | |
| XeLaTeX | 3 | 3 | 0/3 (xdvipdfmx) | 0/3 | never (on demand) | | |

The exports, one compile with the format built (seconds, off → on): C-003 pdfLaTeX 1.349 → 0.703, LuaLaTeX 3.696 →
2.844; E-033 pdfLaTeX 3.204 → 2.320, LuaLaTeX 5.875 → 4.780; F-038 (LuaLaTeX picked) 5.524 → 4.843; F-040 (LuaLaTeX
picked) 4.910 → 4.439. The 8 pdfLaTeX and 3 LuaLaTeX runs without a PDF fail the same way on and off (packages this
machine lacks, documents meant to fail); 2 LuaLaTeX rows are the compile cache answering a repeated line.

**The one LuaLaTeX difference was a pass killed from outside, not a different PDF.** `tester-rtl-arabic` came out 162
bytes smaller with the engines on, once in the full run, then twice in 12 more runs of that file: the same fonts, text
and page, but no bookmarks, the PDF a single pass gives (hyperref writes the bookmarks to `document.out` in one pass
and prints them in the next). A probe of two served passes, run 14 times, caught how: the first served pass exited
**137** (SIGKILL) halfway, leaving a 6-byte `.out`, and the second pass did the first's work. The compile then
finished one pass short. That kill is the test host's 137 (below), which has also killed on-demand `pdflatex` and
`kpsewhich` with no engine started ahead; engines that wait are simply alive longer. **Now handled:** a served pass that
exits 137 gives the compile's files back as it found them and the caller runs it on demand
(`A_served_pass_killed_from_outside_is_run_again_on_demand_from_the_files_it_found`). The full corpus with the engines
on, run again, gave 10/10 LuaLaTeX and 188/188 pdfLaTeX the same.

**Compiles arriving at once** (C-003, pdfLaTeX, 2 engines waiting per format, every PDF compared with the single
compile's):

| At once | On: wall time | Served / missed | Off: wall time | Same as alone |
|---|---|---|---|---|
| 1 | 0.753 s | 2 / 0 | 1.358 s | 1/1 |
| 2 | 0.719 s | 4 / 0 | 1.317 s | 2/2 |
| 3 | 1.043 s | 6 / 0 | 1.274 s | 3/3 |
| 4 | 1.251 s | 7 / 1 | 1.422 s | 4/4 |
| 6 | 1.450 s | 9 / 3 | 1.378 s | 6/6 |

Up to 3 at once (each needs 2 passes, so 6 engines) the waiting engines serve every pass; from 4 some passes start on
demand while engines refill, and the wall time meets the off path's at about 6. A miss costs nothing but the start-up:
the pass runs on demand as today.

**Refill time and memory** (`refill-bench.py`, production's sandbox, 10 engines each, machine quiet: load 1.4–1.6). A
refill is an engine started until it waits on its pipe with its format loaded; memory is read while it waits (PSS
splits the shared pages between the processes sharing them).

| Export | Engine | Refill median | Refill max | PSS | RSS |
|---|---|---|---|---|---|
| C-003 | pdfLaTeX (preamble format) | 0.303 s | 0.437 s | 49.8 MB | 54.8 MB |
| E-033 | pdfLaTeX (preamble format) | 0.306 s | 0.392 s | 49.8 MB | 54.8 MB |
| C-003 | LuaLaTeX | 0.343 s | 0.530 s | 75.1 MB | 80.4 MB |
| E-033 | LuaLaTeX | 0.345 s | 0.400 s | 75.1 MB | 80.4 MB |
| F-038 | LuaLaTeX | 0.341 s | 0.385 s | 75.1 MB | 80.4 MB |
| F-040 | LuaLaTeX | 0.358 s | 0.453 s | 75.1 MB | 80.4 MB |

(F-038 and F-040 don't compile with pdfLaTeX, which is why EngineDetector picks LuaLaTeX for them.) The pool holds at
most 2 engines for each of 4 formats: **8 engines, about 400 MB if all are pdfLaTeX, 600 MB if all are LuaLaTeX**, and
none after 15 minutes without a compile. An engine is ready again about 0.3 s after it starts, less than one pdfLaTeX
pass, so a person compiling every few seconds always finds one waiting.

### Found and fixed on the way: the font cache

The first full run had one real difference, in a LuaLaTeX document with Arabic (`stress-rtl-language-switches`): the
same glyphs drawn, but one glyph's text mapping (what copy and paste gives) was U+0646 on demand and U+FEE5 (its final
form) served ahead. The cause: an on-demand pass writes luaotfload's font cache in the compile folder's `.texmf-var`,
and the next pass loads the font from it; a font read from the cache maps that glyph differently from one read fresh.
Engines started ahead each had their own empty `.texmf-var`, so every pass read the font fresh. Now the compile's cache
files move into the engine's folder before the pass and back after it (file by file: the sandbox binds the name
database's files into those folders read-only, and those stay). `A_second_pass_served_ahead_reads_the_font_cache_the_first_wrote`
keeps it. Worth knowing apart from the pool: in production today the same document can get either mapping, depending
on whether a compile settles in one pass (font read fresh) or two (from the cache).

### XeLaTeX: tried, does not work through the pipe

An XeLaTeX engine started ahead loses the start of the document: given C-003 or F-040 it reports `\newunicodechar`
undefined and characters missing in `nullfont`, as if the preamble were never read, and exits 1 in 0.05 s; the Chinese
file (ctex) compiles but differently from on demand. XeTeX reads its input file in a way a named pipe can't serve. So
XeLaTeX stays on demand (`ReadyEngines.Engines` is pdfLaTeX and LuaLaTeX; `Fits` says no, as the 3 XeLaTeX files in the
corpus show). Separately, two on-demand XeLaTeX compiles of the same file already differ in production: xdvipdfmx names
font subsets at random (`EABKHT+LMRoman12-Bold` one time, `UPZCTZ+…` the next).

### Not tested

- **Production's own machine and load.** Every number here is from the dev machine (8 cores, other services running).
  Production's CPU, memory and compile mix are Zayd's to check before `LILIA_READY_ENGINES=on`.
- **`LILIA_TEX_RUN_AS` (setpriv) mode.** The pool is off there by design (an engine could outlive a crashed API);
  not tried.
- **Through the API process itself** for this proof: it ran in the test host with the render service; the 5099 API
  run (above) was C-003 only.
- **Formats changing under a waiting engine.** `DocumentFormats` prunes to its 40 newest; a waiting engine holds its
  format file open (Linux keeps it readable), not exercised.
- **The midnight and 5-minute replacement** (`MaxAge`): unit-level only; no run crossed midnight.
- **Many users at once beyond 6 compiles**, and compiles with `CompileSlots`' per-person limit (the test has no person).
- **Documents with a bibliography** (BibTeX between passes) in the served path: the corpus has few, not counted apart.
- **Who sends the 137.** A sandboxed TeX process is now and then SIGKILLed in the test host: on-demand `pdflatex` and
  `kpsewhich` early in a run, and served LuaLaTeX passes (3 compiles in about 20 of the Arabic file). Ruled out: the
  kernel's out-of-memory killer and AppArmor (nothing in the kernel log), bubblewrap's `--die-with-parent` firing when the
  thread that started it exits (tried from .NET and from Python: the child lives), and the tests (none kill
  processes). The pool itself doesn't kill a served engine: Take and Sweep dequeue from the same queue. A system-wide
  trace of every SIGKILL (`bpftrace` on `signal:signal_generate`) over about 20 minutes of runs caught no 137, only the
  expected kills (each sandbox's own teardown, pools disposed at a test's end). Never seen in the API's logs (its boot
  self-test requires 0 and passes). Served passes are now covered (above); a pass on demand killed the same way would
  still finish a compile one pass short, in production as here, if it happens there. An open question for Zayd.
- **The limits are constants** (2 per format, 4 formats, 5 min, 15 min idle), not configuration.

## Preamble ahead, keyed by the preamble's hash: how often preambles repeat (9 Dec 2026)

Zayd #318's proposal after reviewing #790: an engine that has read a preamble up to `\begin{document}` is in the
same state for every document with that preamble, so one waiting engine could serve them all, and LuaLaTeX (no
preamble format) would get its preamble ahead too. `preamble-heads.py` measures how often preambles repeat.

- **The raw preamble is unique per document.** Lilia's preamble ends with the document's own lines: an
  `\AtBeginDocument` hook carrying `pdftitle`, then `\title`, `\author`, `\date` (4 or 5 lines). Hashed whole, no
  two documents share one (16 distinct for 38 documents, and those 16 only because the onboarding samples repeat
  per person with the same titles).
- **Without that tail they repeat.** The *head* (everything before it) is what a waiting engine would read ahead;
  the tail goes down the pipe with the body, still before `\begin{document}`, so TeX's state is the same as a cold
  run's.

| Sample | Documents | Distinct heads | Top 4 cover | LuaLaTeX documents sharing a head |
|---|---|---|---|---|
| Dev machine's database (preview LaTeX: 4 onboarding samples × 6 people, 6 system templates, 4 test exports) | 38 | 10 | 32 (84%) | 0 of 2 (Arabic, Russian: one each) |
| Exports C-003, E-033, F-038, F-040, thesisd | 5 | 4 | 5 | 0 of 2 |

- **What makes heads differ**, from the diffs: the class and its options (`11pt` / `12pt`, article / report / book),
  the look (widow and club penalties), the language (Arabic adds 107 lines: babel, bidi, fonts), and packages
  content pulls in. The most common head (22 of 38) covers CVs, reports, books, C-003 and E-033 alike.
- **No head reads a file outside the TeX tree** (no `\input`, `\addbibresource`, `\includegraphics`; `\IfFileExists`
  only on `.sty`, fonts by name). The head's text is a sound key on one TeX installation.
- **Preview LaTeX and the zip export differ** (C-003's head is 430 lines in one, 437 in the other): the key must be
  taken on the text the compile actually sends.
- **Not measured: the real mix.** The dev database is mostly test copies and onboarding samples, which inflate
  sharing for pdfLaTeX and have almost no LuaLaTeX documents. The decisive number is the test copy's: how many
  LuaLaTeX documents share a head (that is, how many per language and class). Run
  `preamble-heads.py <folder of exported .tex or preview JSON>` on it.
