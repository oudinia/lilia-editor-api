# #318 E2: resume a compile from a fork checkpoint

Research only (8 Dec 2026, Omar, after E1 in `tools/research/tex-e1/`, PR #785). No API code uses or refers to anything
here. Oussama approved the engine patch on 8 Dec (11:52) as a **local research build**: pdfTeX and LuaTeX built from TeX
Live's own release source, in a container, with a patch kept as a file. The installed TeX Live is never changed,
production keeps stock TeX Live, and nothing is sent upstream.

**The question:** after a one-word edit, how fast can the new PDF be ready if the engine resumes from a copy of itself
taken just before the edited line, instead of compiling again? The aim is −75% against the same machine's cold compile,
with −60% as the floor, and every PDF byte-identical to cold.

**The answer, in short:** a 2-page paper is at **−79%** on pdfLaTeX (0.119 s, target ≤ 0.149 s) and **−84%** on
LuaLaTeX. The Russian and Arabic documents are at **−85%** and **−82%**. All 135 timed PDFs, and the 120 untimed re-runs
that lay fresh checkpoints, are byte-identical to cold. Long documents stay below the floor for two measured reasons:
E-033's edits force a second pass that has to start at `\begin{document}`, and on thesisd everything after an early
edit still has to be typeset again. Details below.

## What's here

| File | What it does |
|---|---|
| `engine/lilia-ckpt.c` | The checkpoint code (~300 lines). Included into the two engines and called at the top of `input_line()`. Without `LILIA_CKPT_DIR` in the environment it does nothing. |
| `engine/lilia-ckpt.patch` | The patch against TeX Live 2026.1's source: the file above, plus a 3-line hook in `texk/web2c/lib/texmfmp.c` (pdfTeX) and in `texk/web2c/luatexdir/luatex.c` (LuaTeX, LuaHBTeX). |
| `engine/make-engines.sh` | Rebuilds everything from scratch: downloads the source at the pinned revision, applies the patch, builds `pdftex` and `luahbtex` in an Ubuntu 24.04 container, and makes a side TeX tree with its own formats that links to the installed TeX Live. |
| `engine/build.sh`, `build-in-docker.sh`, `Dockerfile` | The container build that `make-engines.sh` runs. |
| `e2c.py` | The checkpoint harness: cold (stock engine) against resume-from-checkpoint (patched engine), 15 edits made one after another, every PDF compared byte for byte. |
| `e2a.py` | The earlier harness: cold against warm-on-a-pipe (no engine change). `e2c.py` reuses its cold path. |
| `run-ck.sh`, `ck-summary.py` | The full table: every case and engine, pinned; then the markdown table. |
| `ckmap.py` | Resume time from each checkpoint of an unchanged document. It found the font-map trap (trap 2). |
| `ckdiff.py` | Is each checkpoint's resume byte-identical to a plain compile? It found the working-folder trap (trap 3). |
| `samepdf.sh` | The installed engine against the side build on the same file: same PDF bytes? |
| `readtest.py` | A document that keeps a file open with `\openin` and `\read`s one line per paragraph across the checkpoints (the read stream's buffer half used at the cut). Every resume byte-identical on both engines. |
| `e2prof.py` | Where a warm compile's time goes: the real body against an empty one (the fixed end cost). |
| `results/` | `checkpoint-table.md` and the raw JSON lines (`raw/`), including the 11:41 warm runs (`quiet-*`). |

```bash
# once (~15 min, ~3 GB): the source at svn r78399, patched, built; the side tree with formats
tools/research/tex-e2/engine/make-engines.sh /tmp/tl-build /tmp/tl-ckpt
# the table (cold uses the installed engine; E2C_BIN is the patched one)
export PATH=$HOME/texlive/current/bin/x86_64-linux:$PATH E2C_BIN=/tmp/tl-ckpt/bin/x86_64-linux E2_CPUS=6,7
python3 tools/research/tex-e2/e2c.py <case.tex> 15 pdflatex
```

## How it works

**The engine side** (`lilia-ckpt.c`):
- **When.** Before TeX reads line *n* of the main file, everything it has done depends only on lines 1..*n*−1 and the
  files read so far: nothing after has been read. The main line forks there, at the `\begin{document}` line, the
  `\end{document}` line, and every *k* lines in between (*k* = body lines / 32, so about 32 checkpoints whatever the
  length).
- **The checkpoint.** The child stays frozen, waiting on a FIFO. It holds a record of every open file: descriptor,
  flags, offset and path. The parent makes the FIFO before the fork and writes a small meta file after it, then carries
  on, untouched.
- **A resume.** The controller writes `R <lay> <file>` to the checkpoint's FIFO. The checkpoint forks a resumer and
  waits for it.
  - The resumer enters the working folder again by its path.
  - Each file open for writing (log, `.aux`, `.toc`, `.out`, the PDF) becomes a new file at its path, holding the first
    *offset* bytes of the checkpoint's copy, renamed into place. No one else's file is ever truncated.
  - Each file open for reading is reopened through `/proc/self/fd` at its offset, so offsets aren't shared.
  - The main file is replaced by the edited one at the same byte offset, and the stdio buffer is dropped.
  - Then it returns into `input_line()` and TeX carries on with line *n* of the new text. TeX's memory, the loaded
    fonts, PDF object numbers and Lua state are simply the fork's copy.
  - When it exits, the checkpoint writes its exit status to an ack FIFO.
  - The checkpoint survives, so it can serve the next edit.
- **pdfTeX's font map.** pdfTeX reads `pdftex.map` (5.6 MB) at the first page. The patch reads it just before the first
  checkpoint instead (`LILIA_CKPT_PRELOAD`, trap 2).

**The harness side** (`e2c.py`), as Zayd asked on 8 Dec:
- **Cold.** Production's path with the installed engine: the preamble format for pdfLaTeX, the previous compile's
  `.aux`/`.out`/`.toc` kept, one pass, and a second if the `.aux` changed or the log asks.
- **Edits come one after another** (v1 → v2 → …), each a seeded one-word swap in the body.
- **Pass 1.** The newest usable checkpoint before the edited line resumes. Every checkpoint after it is killed, because
  those belong to the old text.
- **Pass 2,** when production would run one, resumes from the `\begin{document}` checkpoint with the new `.aux` in place.
- **Which checkpoints are usable.** Each checkpoint remembers which kept files it was made with, and is used only if
  those are still the ones in place. `\begin{document}` is always usable, because nothing has read them yet.
- **Fresh checkpoints.** After answering, an untimed second resume of the same edit lays fresh checkpoints, and its PDF
  is checked too. Laying them inside the timed resume is the "inline" row (trap 5).
- **The rule:** each PDF is compared byte for byte with the cold PDF of the same source, built at the same path
  (`SOURCE_DATE_EPOCH=0`, `FORCE_SOURCE_DATE=1`). A mismatch is a failure, never a result.

## Results (8 Dec 2026, TeX Live 2026, the dev machine, engine pinned to CPUs 6–7)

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
| C-003, inline laying | pdfLaTeX | 0.571 s | 0.179 s | −69% | 14/14 | 0 | 56% | 38 | 115 MB |

- **Cold** is the installed engine. **Checkpoint** is the side build, which runs **6–7% slower** than the installed
  engine on the same file with the same PDF bytes (`samepdf.sh`; pdfLaTeX median 1.25 s against 1.17 s, LuaLaTeX 1.70 s
  against 1.61 s). So the percentages are, if anything, conservative.
- **Medians** over the edits. "Edit position" is the edited line's place in the body. "Edits that reflow" are edits where
  pdftotext's line count changed. PSS is the checkpoints' total from `/proc/<pid>/smaps_rollup`, the most seen during
  the run.
- **For comparison,** the warm engine with no engine change (11:41, `results/raw/quiet-*`): C-003 −64% on pdfLaTeX and
  −84% on LuaLaTeX; E-033 −22% and −31%.
- **F-040 and F-038 on pdfLaTeX:** not applicable. They use fontspec, so pdfLaTeX can't build their preamble format;
  production compiles them with LuaLaTeX.

### Where the −75% stops, measured

**E-033 (both engines): the second pass.**
- Every heading edit changes the `.aux` and hyperref's `.out` (the bookmarks), so production runs a second pass. I
  checked that it is needed: pass 1's PDF differs from pass 2's (the outline title), and the log asks for a rerun.
- hyperref reads the new `.out` at `\begin{document}` and creates the PDF outline objects there, before the body. So the
  second pass can only start from the `\begin{document}` checkpoint, and has to typeset all 300 headings again.

| E-033, two-pass edits | Pass 1, from the nearest checkpoint | Pass 2, from `\begin{document}` | Cold, both passes |
|---|---|---|---|
| pdfLaTeX | 0.541 s | **1.193 s** | 2.924 s |
| LuaLaTeX | 0.634 s | **1.440 s** | 5.095 s |

- Even with pass 1 free, pass 2 alone is −59% on pdfLaTeX (1.19 s against 2.92 s), and −75% would need 0.73 s in all.
- A checkpoint can't help pass 2: its state depends on the new `.out` from `\begin{document}` on.
- What would help is outside the engine: a preamble without the `.out` round trip (the `bookmark` package writes the
  outline in the same run), or a rerun rule that doesn't rerun for bookmark text alone. Both change today's output, so
  they are product choices (option 5 of the 16 Nov report), not tested here.

**thesisd (both engines): everything after the edit is typeset again.** The time follows the edit's position:

| thesisd, one pass | 0–25% | 25–50% | 50–75% | 75–100% |
|---|---|---|---|---|
| pdfLaTeX (vs cold) | 2.126 s (−24%) | 1.805 s (−38%) | 1.197 s (−60%) | 0.373 s (−87%) |
| LuaLaTeX (vs cold) | 2.730 s (−40%) | 2.297 s (−48%) | 1.499 s (−66%) | 0.610 s (−86%) |
| Edits | 7 | 4 | 1 | 3 |

- The seeded edits fell early (median 24%), hence the medians.
- A resume skips what comes before the edit. It still has to typeset everything after it, because TeX's state at the
  next page depends on the edited paragraph.
- Getting early edits to −75% needs the next step, below: noticing that the new run has caught up with the old one, and
  reusing the old run's remaining pages.

**C-003, F-040, F-038:** reached. What's left in C-003's 0.119 s (`ckmap.py`):
- **Resuming from the `\end{document}` line itself costs 0.064 s:** `\enddocument`, reading the `.aux` again, embedding
  the fonts, writing the PDF, exiting. That's the floor for this document.
- **The rest is the body after the edit,** at about 1 ms a line.

### Fewer checkpoints (Zayd, 13:05)

The same 15 edits with 8 and 16 checkpoints spread over the body instead of ~32 (`run-spread.sh`). All PDFs and re-lays
are identical in every row. The re-lay column is the untimed run after each answer that lays the fresh checkpoints, so
answer + re-lay is how often an author can edit before edits queue.

| Case | Engine | Checkpoints | Answer | vs cold | Re-lay after it | PSS |
|---|---|---|---|---|---|---|
| C-003 | pdfLaTeX | 8 (10 live) | 0.102 s | −82% | 0.118 s | 87 MB |
| C-003 | pdfLaTeX | 16 (20) | 0.104 s | −80% | 0.135 s | 101 MB |
| C-003 | pdfLaTeX | 32 (38) | 0.119 s | −79% | 0.210 s | 115 MB |
| C-003 | LuaLaTeX | 8 (10) | 0.236 s | −84% | 0.276 s | 204 MB |
| C-003 | LuaLaTeX | 16 (20) | 0.229 s | −85% | 0.290 s | 209 MB |
| C-003 | LuaLaTeX | 32 (38) | 0.254 s | −84% | 0.353 s | 214 MB |
| thesisd | pdfLaTeX | 8 (10) | 1.901 s | −30% | 2.014 s | 108 MB |
| thesisd | pdfLaTeX | 16 (18) | 1.713 s | −32% | 1.864 s | 145 MB |
| thesisd | pdfLaTeX | 32 (34) | 1.830 s | −36% | 2.210 s | 219 MB |
| thesisd | LuaLaTeX | 8 (10) | 2.398 s | −43% | 2.514 s | 278 MB |
| thesisd | LuaLaTeX | 16 (18) | 2.187 s | −44% | 2.405 s | 303 MB |
| thesisd | LuaLaTeX | 32 (34) | 2.530 s | −43% | 2.838 s | 414 MB |

- **Speed hardly depends on the count.** The redo from the checkpoint to the edit is short next to the rest of the
  document. On C-003 the answer is even slightly faster with fewer checkpoints: fewer pages are shared copy-on-write.
- **The re-lay gets cheaper** (C-003 pdfLaTeX: 0.210 s → 0.118 s), and memory drops by up to half (thesisd pdfLaTeX:
  219 → 108 MB).
- **8–16 checkpoints is the better default.** Oussama's framing (13:13): #318 is for one to three open documents on an
  author's machine or in an editor working on the open file, not for serving many documents from one server. At 8
  checkpoints that's 87–278 MB per document.
- Cold medians differ by a few % between runs (machine noise); each row's percentage compares runs made back to back.

### Cost

- **Laying a checkpoint costs ~5–18 ms,** more on bigger documents (main line against one cold pass: C-003 pdfLaTeX
  0.756 s against 0.557 s for 38, E-033 2.04 s against 1.41 s for 35, thesisd 3.35 s against 2.84 s for 34; on LuaLaTeX
  C-003 1.98 s against 1.57 s for 38). That is the fork, plus the copy-on-write faults as the main line keeps writing to
  pages it now shares.
  - Inline, inside the timed resume, C-003 drops from −79% to −69%. Hence the split: answer first, then lay the fresh
    checkpoints in an untimed re-run.
  - In production that re-run would be a second sandboxed process right after the answer (in the table it took about
    as long as the timed run).
- **Memory:** 3–6 MB of PSS per pdfLaTeX checkpoint and 6–33 MB per LuaLaTeX one, so 115–219 MB per open document on
  pdfLaTeX and 214–414 MB on LuaLaTeX with up to 38 checkpoints.
  - Fewer checkpoints trade memory for redo time.
  - On production each open document would hold its own set.

## Traps (for anyone building this further)

1. **web2c defines `read` as a macro** (Pascal's). C code included into an engine must call `(read)(fd, …)`.
   **`luatex.c` is compiled with `pdfTeX` defined**, so `#if defined(pdfTeX)` doesn't tell the two engines apart.
2. **pdfTeX reads its font map at the first page.**
   - Every checkpoint before page 1 paid 0.11 s on C-003, which is half the resume.
   - The patch reads the default map before the first checkpoint. That is the same map unless a later *unprefixed*
     `\pdfmapfile`/`\pdfmapline` would have replaced it; prefixed ones read the default first anyway (`mapfile.c`,
     `process_map_item`).
   - The byte check guards the rest.
3. **A checkpoint's working folder can disappear.** If the work folder is emptied and made anew, a checkpoint's working
   directory is a deleted folder, and LuaTeX's PDF backend calls `getcwd()` at the end: "Fatal error, no output PDF".
   pdfTeX happened not to mind. The resumer now enters the folder again by its path. The first full run had 0/15
   identical on E-033 LuaLaTeX before this fix.
4. **Open streams at the fork.** `fflush(NULL)` runs before every fork, so no write stream holds unwritten bytes at the
   cut. A read stream's descriptor is ahead of its stdio buffer; the resumer keeps the buffer copy and reopens at the
   descriptor's offset, so the two still agree (`readtest.py`). The main file is the exception: its position is
   `ftell()`, and its buffer is dropped, because the rest comes from the edited file.
   **Output files are open write-only.** Copying a checkpoint's file needs a new read-only open of
   `/proc/self/fd/<n>`; `pread` on the descriptor itself fails with EBADF.
5. **Forks aren't free** (Cost, above). Keep laying fresh checkpoints out of the timed path.
6. **Files the main line rewrote after a checkpoint.** `.toc`, for one, is opened for writing in the body. A resume must
   see the kept files of its own version. The controller puts them back before each resume, always through a new file
   and a rename, never by truncating a path a checkpoint might still hold.
7. **The build:** a parallel `make` of web2c can compile luaharfbuzz before harfbuzz's headers are linked, and LuaTeX
   needs `libs/pplib` built first. `build.sh` builds the libraries one by one, then the engines.

## Limits

- **No sandbox around the checkpoints.** Production's compile runs in bwrap (`--unshare-all --die-with-parent`). A
  checkpoint process per document, living between compiles, would need its own sandbox and a lifetime (idle timeout,
  kill on preamble change). The resumer's file juggling stays inside the work folder, but none of this is measured
  under bwrap.
- **Edits are one-word swaps,** seeded, one after another, 15 per row, with lines never added or removed. A real editor
  sends bigger changes; anything before the first changed line is still reusable.
- **thesisd's figures aren't in the corpus,** so it compiles with "file not found" errors (rc 1). Cold and checkpoint
  hit the same errors, and every PDF is compared.
- **One machine,** pinned, 15 edits a row. Each row is good for comparing cold and checkpoint, rough as absolutes.
- **The patched engine is ours to carry** through every TeX Live release (the 16 Nov report's option 11: 2–3 weeks plus a
  yearly re-port). This PR doesn't propose shipping it.

## Next step, if wanted (E2b)

Reuse the old run's pages after the edit.
- E1 found that 76 of 80 edits change exactly one page. At a later checkpoint line the resumer's TeX state is then
  likely equal to the old run's state at the same line, apart from the PDF byte offsets.
- Detect that (a hash of TeX's arrays and the PDF writer's state), stop the resumer, and take the old run's PDF from
  there with the cross-reference offsets shifted.
- That would take thesisd's early edits from −24% toward the late-edit −87%. It touches the PDF writer, so it's a bigger
  step than this one.
