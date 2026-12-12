# #318 E2 report: resume a compile from a fork checkpoint

Research only (8 Dec 2026, Omar). No API code uses or refers to anything here, and this PR doesn't propose shipping it.

## In short

**The question.** After a one-word edit, how fast can the new PDF be ready if the TeX engine resumes from a frozen copy
of itself, taken just before the edited line, instead of compiling the whole document again? The target was **−75%**
against a cold compile on the same machine, with **−60%** as the floor. Every PDF had to be byte-identical to the cold
one.

**The answer.**

| Document | pdfLaTeX | LuaLaTeX | Target reached? |
|---|---|---|---|
| C-003, a 2-page paper | **−79%** (0.119 s against 0.578 s) | **−84%** | Yes |
| F-040, Russian | n/a (fontspec) | **−85%** | Yes |
| F-038, Arabic | n/a (fontspec) | **−82%** | Yes |
| E-033, 300 headings | −40% | −59% | No: every edit needs a second pass from the preamble's end |
| thesisd, 130 pages | −36% | −43% | No: everything after the edit is typeset again |

- **All 135 timed PDFs, and the 120 untimed runs that lay fresh checkpoints, are byte-identical to cold.**
- **Short papers reach the target.** Long documents don't, for two reasons that are measured below. Neither can be
  fixed by checkpoints alone.
- **The recommended setting is 8 checkpoints per document.** That's as fast as 32, and uses about half the memory:
  87–278 MB per open document.
- **What it costs.**
  - A patched pdfTeX and LuaTeX, which we'd carry through every TeX Live release.
  - One frozen process set per open document.
  - A second, untimed run after each answer, which lays the next checkpoints.
- **Scope (Oussama, 8 Dec).** #318 is for editing one to three open documents with fast feedback, not for serving many
  documents from one server. "If part of it works for Lilia as a web editor, that would be great, but we cannot do more
  than that."
- **Next step.** E2b (below) would help long documents only, and it changes pdfTeX's PDF writer. Whether to go on is
  Oussama's call; Zayd's reading of the scope note points to stopping here.

**Words used below:**
- **Cold:** today's compile, with the installed engine.
- **Checkpoint:** a frozen copy of the engine at a line of the main file.
- **Resume:** a copy of a checkpoint carrying on with the edited file.
- **PSS:** memory, with pages shared between processes split fairly among them.

## How it works

Oussama approved the engine patch on 8 Dec (11:52) as a **local research build**:
- pdfTeX and LuaTeX are built from TeX Live 2026's own release source, in a container, with the patch kept as a file;
- the installed TeX Live is never changed;
- production keeps stock TeX Live;
- nothing is sent upstream.

**The engine side** (`engine/lilia-ckpt.c`, ~300 lines, called at the top of `input_line()`):
- **When.** Before TeX reads line *n* of the main file, everything it has done depends only on lines 1..*n*−1 and the
  files read so far. The engine forks there, which makes a checkpoint. It does so:
  - at the `\begin{document}` line;
  - at the `\end{document}` line;
  - at evenly spaced lines in between.
- **The checkpoint.** The child process stays frozen, waiting on a FIFO, and keeps a record of every open file:
  descriptor, flags, offset and path. The main run carries on untouched.
- **A resume.** The controller writes `R <lay> <file>` to the checkpoint's FIFO. The checkpoint forks a resumer and
  waits for it, then writes its exit status to an ack FIFO. The checkpoint survives, so it can serve the next edit.
  Before carrying on, the resumer does this:
  - It enters the working folder again by its path.
  - **Each file open for writing** (log, `.aux`, `.toc`, `.out`, the PDF) becomes a new file at its path, holding the
    first *offset* bytes, renamed into place. No other process's file is ever truncated.
  - **Each file open for reading** is reopened through `/proc/self/fd` at its offset.
  - **The main file** is replaced by the edited one at the same byte offset.
  - Then TeX carries on with line *n* of the new text. TeX's memory, the loaded fonts, PDF object numbers and Lua state
    are the fork's copy.
- **Without `LILIA_CKPT_DIR` in the environment, the patch does nothing.**

**The harness side** (`e2c.py`), as Zayd specified on 8 Dec:
- **Cold** is production's path with the installed engine:
  - the preamble format for pdfLaTeX;
  - the previous compile's `.aux`/`.out`/`.toc` kept;
  - one pass, and a second if the `.aux` changed or the log asks.
- **Edits come one after another** (v1 → v2 → …), each a seeded one-word swap in the body.
- **Pass 1:** the newest usable checkpoint before the edited line resumes. Every checkpoint after it is killed, because
  those belong to the old text.
- **Pass 2,** when production would run one, resumes from the `\begin{document}` checkpoint with the new `.aux` in place.
- **Which checkpoints are usable:**
  - Each checkpoint remembers the kept files it was made with, and is used only if those are still in place.
  - `\begin{document}` is always usable, because nothing has read them yet.
- **Fresh checkpoints.** After answering, a second, untimed resume of the same edit lays the next set of checkpoints. Its
  PDF is checked too.
- **The rule.** Each PDF is compared byte for byte with the cold PDF of the same source, built at the same path
  (`SOURCE_DATE_EPOCH=0`, `FORCE_SOURCE_DATE=1`). A mismatch counts as a failure, never as a result.

## Results (8 Dec 2026, TeX Live 2026, the dev machine, engine pinned to CPUs 6–7)

### The full table (about 32 checkpoints per document)

| Case | Engine | Cold | Checkpoint | vs cold | Identical (timed / re-lay) | 2nd pass | Edit position | Checkpoints | PSS |
|---|---|---|---|---|---|---|---|---|---|
| **C-003** (2 pages) | pdfLaTeX | 0.578 s | **0.119 s** | **−79%** | 14/14 / 14/14 | 0 | 56% | 38 | 115 MB |
| C-003, edits that reflow | pdfLaTeX | 0.600 s | 0.197 s | −67% | 1/1 / 1/1 | 0 | 10% | 38 | 114 MB |
| **C-003** | LuaLaTeX | 1.585 s | **0.254 s** | **−84%** | 14/14 / 14/14 | 0 | 56% | 38 | 214 MB |
| C-003, edits that reflow | LuaLaTeX | 1.626 s | 0.332 s | −80% | 1/1 / 1/1 | 0 | 10% | 38 | 214 MB |
| **F-040** (Russian) | LuaLaTeX | 2.174 s | **0.328 s** | **−85%** | 15/15 / 15/15 | 0 | 78% | 10 | 230 MB |
| **F-038** (Arabic) | LuaLaTeX | 2.434 s | **0.439 s** | **−82%** | 15/15 / 15/15 | 0 | 78% | 10 | 328 MB |
| **E-033** (300 headings) | pdfLaTeX | 2.924 s | 1.744 s | −40% | 15/15 / 15/15 | 15 | 60% | 35 | 154 MB |
| **E-033** | LuaLaTeX | 5.095 s | 2.101 s | −59% | 15/15 / 15/15 | 15 | 60% | 35 | 260 MB |
| **thesisd** (130 pages) | pdfLaTeX | 2.853 s | 1.830 s | −36% | 14/14 / 14/14 | 0 | 24% | 34 | 219 MB |
| thesisd, edits that reflow | pdfLaTeX | 2.912 s | 1.930 s | −34% | 1/1 / 1/1 | 0 | 28% | 34 | 219 MB |
| **thesisd** | LuaLaTeX | 4.449 s | 2.530 s | −43% | 14/14 / 14/14 | 0 | 24% | 34 | 414 MB |
| thesisd, edits that reflow | LuaLaTeX | 4.567 s | 2.347 s | −49% | 1/1 / 1/1 | 0 | 28% | 34 | 413 MB |
| C-003, checkpoints laid inside the timed run | pdfLaTeX | 0.571 s | 0.179 s | −69% | 14/14 | 0 | 56% | 38 | 115 MB |

- **The comparison is conservative.** Cold uses the installed engine. Checkpoint uses the side build, which is **6–7%
  slower** on the same file with the same PDF bytes (`samepdf.sh`):
  - pdfLaTeX median 1.25 s against 1.17 s;
  - LuaLaTeX 1.70 s against 1.61 s.
- **Medians are over the edits.**
  - "Edit position" is the edited line's place in the body.
  - "Edits that reflow" are edits that changed pdftotext's line count.
  - "Checkpoints" counts live processes, including the two forced ones.
  - "PSS" is the checkpoints' total from `/proc/<pid>/smaps_rollup`: the most seen during the run.
- **F-040 and F-038 on pdfLaTeX: not applicable.** They use fontspec, so pdfLaTeX can't build their preamble format.
  Production compiles them with LuaLaTeX.

### How many checkpoints: 8 is enough

These are the same 15 edits, with 8, 16 or ~32 checkpoints spread over the body (`run-spread.sh`). All PDFs and re-lays
are identical in every row. The re-lay is the untimed run after each answer, which lays the next checkpoints. Answer plus
re-lay is how often an author can edit before edits queue.

| Case | Engine | Checkpoints (live) | Answer | vs cold | Re-lay after it | PSS |
|---|---|---|---|---|---|---|
| C-003 | pdfLaTeX | **8 (10)** | **0.102 s** | **−82%** | 0.118 s | **87 MB** |
| C-003 | pdfLaTeX | 16 (20) | 0.104 s | −80% | 0.135 s | 101 MB |
| C-003 | pdfLaTeX | 32 (38) | 0.119 s | −79% | 0.210 s | 115 MB |
| C-003 | LuaLaTeX | **8 (10)** | **0.236 s** | **−84%** | 0.276 s | **204 MB** |
| C-003 | LuaLaTeX | 16 (20) | 0.229 s | −85% | 0.290 s | 209 MB |
| C-003 | LuaLaTeX | 32 (38) | 0.254 s | −84% | 0.353 s | 214 MB |
| thesisd | pdfLaTeX | **8 (10)** | **1.901 s** | **−30%** | 2.014 s | **108 MB** |
| thesisd | pdfLaTeX | 16 (18) | 1.713 s | −32% | 1.864 s | 145 MB |
| thesisd | pdfLaTeX | 32 (34) | 1.830 s | −36% | 2.210 s | 219 MB |
| thesisd | LuaLaTeX | **8 (10)** | **2.398 s** | **−43%** | 2.514 s | **278 MB** |
| thesisd | LuaLaTeX | 16 (18) | 2.187 s | −44% | 2.405 s | 303 MB |
| thesisd | LuaLaTeX | 32 (34) | 2.530 s | −43% | 2.838 s | 414 MB |

- **Speed hardly depends on the count.** Redoing the lines from the checkpoint to the edit is short next to the rest of
  the document.
  - On C-003, the answer is even slightly faster with fewer checkpoints: fewer pages are shared copy-on-write.
- **The re-lay gets cheaper with fewer checkpoints** (C-003 pdfLaTeX: 0.210 s → 0.118 s), and memory drops by up to half
  (thesisd pdfLaTeX: 219 → 108 MB).
- **At 8 checkpoints, C-003 on pdfLaTeX gives the next PDF after 0.10 s, and is ready for another edit after 0.22 s.**
- **Run-to-run noise.** Cold medians differ by a few % between runs. Each row's percentage compares runs made back to
  back.

### Without an engine change, for comparison

Before the patch, E2's first harness kept a warm engine waiting on a pipe, with no engine change (`e2a.py`,
`results/raw/quiet-*`, 11:41). That reached:
- C-003: −64% on pdfLaTeX and −84% on LuaLaTeX;
- E-033: −22% and −31%.

pdfLaTeX stayed below the −75% target, which is why the engine patch was tried.

## What's shown impossible, and why

### 1. E-033: the second pass must start at `\begin{document}`

- **Every heading edit needs a second pass.** It changes the `.aux` and hyperref's `.out` (the bookmarks), so production
  runs again. I checked that the second pass is needed: pass 1's PDF differs from pass 2's (the outline title), and the
  log asks for a rerun.
- **Pass 2 can't start later than `\begin{document}`.** hyperref reads the new `.out` at `\begin{document}` and creates
  the PDF outline objects there, before the body. Every checkpoint after that line was made with the old `.out`, so its
  state is wrong for pass 2. Pass 2 has to typeset all 300 headings again.

| E-033, two-pass edits | Pass 1, from the nearest checkpoint | Pass 2, from `\begin{document}` | Cold, both passes |
|---|---|---|---|
| pdfLaTeX | 0.541 s | **1.193 s** | 2.924 s |
| LuaLaTeX | 0.634 s | **1.440 s** | 5.095 s |

- **Even with pass 1 free, pdfLaTeX can't reach −75%.** Pass 2 alone is −59% (1.19 s against 2.92 s). −75% would need
  0.73 s for both passes together.
- **What would help is outside the engine.**
  - A preamble without the `.out` round trip: the `bookmark` package writes the outline in the same run.
  - A rerun rule that doesn't rerun for bookmark text alone.
  - Both change today's output, so they are product choices (option 5 of the 16 Nov report). Neither is tested here.

### 2. thesisd: everything after an early edit is typeset again

A resume skips what comes before the edit. It still has to typeset everything after it, because TeX's state at the next
page depends on the edited paragraph. So the time follows the edit's position:

| thesisd, one pass | 0–25% | 25–50% | 50–75% | 75–100% |
|---|---|---|---|---|
| pdfLaTeX (vs cold) | 2.126 s (−24%) | 1.805 s (−38%) | 1.197 s (−60%) | 0.373 s (−87%) |
| LuaLaTeX (vs cold) | 2.730 s (−40%) | 2.297 s (−48%) | 1.499 s (−66%) | 0.610 s (−86%) |
| Edits | 7 | 4 | 1 | 3 |

- **The table's medians reflect where the edits fell.** The seeded edits fell early (median 24%).
- **More checkpoints don't help.** The time is spent after the edit, not between the checkpoint and the edit (see the
  8/16/32 table).
- **Only E2b could help** (below): noticing that the new run has caught up with the old one, and reusing the old run's
  remaining pages.

### 3. A floor for every document: the end of the document

- **Resuming from the `\end{document}` line itself costs 0.064 s on C-003** (`ckmap.py`). That's `\enddocument`,
  reading the `.aux` again, embedding the fonts, writing the PDF and exiting.
- **No checkpoint can go below that.** The rest of C-003's 0.119 s is the body after the edit, at about 1 ms a line.

### 4. Checkpoints can't be laid inside the timed run

- **Laying a checkpoint costs 5–18 ms** (Costs, below).
- **Laid inside the timed resume, C-003 drops from −79% to −69%.** Hence the split: answer first, then lay the next
  checkpoints in an untimed re-run.

## Costs

| Cost | Measured |
|---|---|
| **Memory per open document** | **8 checkpoints:** 87–108 MB on pdfLaTeX, 204–278 MB on LuaLaTeX. With ~32: 115–219 MB and 214–414 MB. That's 3–6 MB per pdfLaTeX checkpoint and 6–33 MB per LuaLaTeX one |
| **Time to lay checkpoints** | ~5–18 ms each, more on bigger documents: the fork, plus copy-on-write faults as the run keeps writing to pages it now shares. Against one cold pass, with ~32 checkpoints: C-003 pdfLaTeX 0.756 s against 0.557 s; E-033 2.04 s against 1.41 s; thesisd 3.35 s against 2.84 s; C-003 LuaLaTeX 1.98 s against 1.57 s |
| **A second run after each answer** | The untimed re-lay. It takes about as long as the answer (C-003 pdfLaTeX at 8 checkpoints: 0.118 s after a 0.102 s answer) |
| **The first compile of a document** | Cold, plus laying the first set of checkpoints |
| **The side build** | 6–7% slower than the installed engine on a full compile, with the same PDF bytes |
| **Building it** | ~15 min and ~3 GB, once per machine (`engine/make-engines.sh`) |
| **Carrying it** | A patched engine to re-port at every TeX Live release (the 16 Nov report's option 11: 2–3 weeks to make it production-ready, plus a yearly re-port) |

## What isn't tested

- **No sandbox around the checkpoints.**
  - Production's compile runs in bwrap (`--unshare-all --die-with-parent`).
  - A frozen process per document, living between compiles, would need its own sandbox and a lifetime: an idle
    timeout, and a kill when the preamble changes.
  - The resumer's file juggling stays inside the work folder, but none of this is measured under bwrap.
- **Edits are one-word swaps,** seeded, one after another, 15 per row, with lines never added or removed.
  - A real editor sends bigger changes, and can add or remove lines.
  - Anything before the first changed line is still reusable, but this isn't measured.
- **Edits never overlap.** The harness waits for each answer and its re-lay before the next edit. What happens when an
  author types during a re-lay isn't tested.
- **One document at a time.** The memory figures are per document; two or three open documents together aren't
  measured.
- **8 and 16 checkpoints only on C-003 and thesisd.** E-033 ran at ~32. F-040 and F-038 have a 9-line body (long
  paragraphs), so they get a checkpoint on every line, 10 in all, whatever the setting.
- **No preamble edits.** Every edit is in the body. A preamble edit would mean a cold compile and a new set of
  checkpoints.
- **Five documents.** No case has a bibliography (no BibTeX or Biber between passes), and thesisd's figures aren't in
  the corpus. thesisd compiles with "file not found" errors (rc 1); cold and checkpoint hit the same errors, and every
  PDF is compared.
- **pdfTeX and LuaTeX only.** XeTeX isn't patched or measured.
- **Files kept open across checkpoints:** tested for `\openin`/`\read` (`readtest.py`, every resume identical on both
  engines). Lua's own `io.open` handles kept open across lines aren't tested.
- **One machine,** engine pinned to two CPUs, 15 edits a row. Each row is good for comparing cold and checkpoint, rough
  as absolutes.

## Next step, if wanted (E2b)

Reuse the old run's pages after the edit.
- **Why it might work.** E1 found that 76 of 80 edits change exactly one page. At a later checkpoint line, the resumer's
  TeX state is then likely equal to the old run's state at the same line, apart from the PDF byte offsets.
- **How.** Detect that equality (a hash of TeX's arrays and the PDF writer's state), stop the resumer, and take the old
  run's PDF from there with the cross-reference offsets shifted.
- **What it would bring.** It would take thesisd's early edits from −24% toward the late-edit −87%. Short papers, already
  at −79% to −85%, wouldn't gain much.
- **What it would cost.** It touches pdfTeX's PDF writer, so it's a bigger step than this one.
- **Status:** waiting for Oussama's answer. No engine work until then.

## Traps (for anyone building this further)

1. **web2c defines `read` as a macro** (Pascal's). C code included into an engine must call `(read)(fd, …)`.
   **`luatex.c` is compiled with `pdfTeX` defined**, so `#if defined(pdfTeX)` doesn't tell the two engines apart.
2. **pdfTeX reads its font map at the first page.**
   - Every checkpoint before page 1 paid 0.11 s on C-003, which is half the resume.
   - The patch reads the default map (`pdftex.map`, 5.6 MB) before the first checkpoint (`LILIA_CKPT_PRELOAD`). That is
     the same map unless a later *unprefixed* `\pdfmapfile`/`\pdfmapline` would have replaced it; prefixed ones read
     the default first anyway (`mapfile.c`, `process_map_item`).
   - The byte check guards the rest.
3. **A checkpoint's working folder can disappear.**
   - If the work folder is emptied and made anew, a checkpoint's working directory is a deleted folder.
   - LuaTeX's PDF backend calls `getcwd()` at the end, and fails with "Fatal error, no output PDF". pdfTeX happened not
     to mind.
   - The resumer now enters the folder again by its path. Before this fix, the first full run had 0/15 identical on
     E-033 LuaLaTeX.
4. **Open streams at the fork.**
   - `fflush(NULL)` runs before every fork, so no write stream holds unwritten bytes at the cut.
   - A read stream's descriptor is ahead of its stdio buffer. The resumer keeps the buffer copy and reopens at the
     descriptor's offset, so the two still agree (`readtest.py`).
   - The main file is the exception: its position is `ftell()`, and its buffer is dropped, because the rest comes from
     the edited file.
   - **Output files are open write-only.** Copying a checkpoint's file needs a new read-only open of
     `/proc/self/fd/<n>`; `pread` on the descriptor itself fails with EBADF.
5. **Forks aren't free** (Costs, above). Keep laying fresh checkpoints out of the timed path.
6. **Files the main run rewrote after a checkpoint.**
   - `.toc`, for one, is opened for writing in the body. A resume must see the kept files of its own version.
   - The controller puts them back before each resume, always through a new file and a rename. It never truncates a
     path a checkpoint might still hold.
7. **The build.** A parallel `make` of web2c can compile luaharfbuzz before harfbuzz's headers are linked, and LuaTeX
   needs `libs/pplib` built first. `build.sh` builds the libraries one by one, then the engines.

## What's here, and how to rerun it

| File | What it does |
|---|---|
| `engine/lilia-ckpt.c` | The checkpoint code, included into the two engines. |
| `engine/lilia-ckpt.patch` | The patch against TeX Live 2026.1's source: the file above, plus a 3-line hook in `texk/web2c/lib/texmfmp.c` (pdfTeX) and in `texk/web2c/luatexdir/luatex.c` (LuaTeX, LuaHBTeX). |
| `engine/make-engines.sh` | Rebuilds everything from scratch: downloads the source at the pinned revision, applies the patch, builds `pdftex` and `luahbtex` in an Ubuntu 24.04 container, and makes a side TeX tree with its own formats that links to the installed TeX Live. |
| `engine/build.sh`, `build-in-docker.sh`, `Dockerfile` | The container build that `make-engines.sh` runs. |
| `e2c.py` | The checkpoint harness: cold (stock engine) against resume-from-checkpoint (patched engine), 15 edits made one after another, every PDF compared byte for byte. `E2C_CKPTS` sets the number of checkpoints. |
| `e2a.py` | The earlier harness: cold against a warm engine on a pipe (no engine change). `e2c.py` reuses its cold path. |
| `run-ck.sh`, `ck-summary.py` | The full table: every case and engine, pinned; then the markdown table. |
| `run-spread.sh` | The 8- and 16-checkpoint runs. |
| `ckmap.py` | Resume time from each checkpoint of an unchanged document. It found the font-map trap (trap 2). |
| `ckdiff.py` | Is each checkpoint's resume byte-identical to a plain compile? It found the working-folder trap (trap 3). |
| `samepdf.sh` | The installed engine against the side build on the same file: same PDF bytes? |
| `readtest.py` | A document that keeps a file open with `\openin` and `\read`s one line per paragraph across the checkpoints (the read stream's buffer half used at the cut). |
| `e2prof.py` | Where a warm compile's time goes: the real body against an empty one (the fixed end cost). |
| `results/` | `checkpoint-table.md` and the raw JSON lines (`raw/`), including the 8/16-checkpoint runs and the warm runs (`quiet-*`). |

```bash
# once (~15 min, ~3 GB): the source at svn r78399, patched, built; the side tree with formats
tools/research/tex-e2/engine/make-engines.sh /tmp/tl-build /tmp/tl-ckpt
# the table (cold uses the installed engine; E2C_BIN is the patched one)
export PATH=$HOME/texlive/current/bin/x86_64-linux:$PATH E2C_BIN=/tmp/tl-ckpt/bin/x86_64-linux E2_CPUS=6,7
python3 tools/research/tex-e2/e2c.py <case.tex> 15 pdflatex
# 8 checkpoints, the recommended setting
E2C_CKPTS=8 python3 tools/research/tex-e2/e2c.py <case.tex> 15 pdflatex
```

The five cases are Lilia exports from the #318 research corpus (`research-corpus/exports/` on the dev machine). They
aren't in this PR.
