# #318 E2b: reuse the old run's pages after an edit (paused, 12 Dec 2026)

Research only. A local pdfTeX build (TeX Live untouched, nothing upstream, nothing shipped). It builds on E2
(`../tex-e2`, PR #787): checkpoints forked at line boundaries, so a compile resumes from the last checkpoint
before the edit. E2 still typesets everything after the edit again. E2b tries to stop early: once the new run's
state matches the old run's, the old run's pages are reused.

**Parked** on 8 Dec at Oussama's request, resumed on 12 Dec, and **paused again on 12 Dec** for Lilia for Typst
(proof of concept 2). This branch holds the work as it stood; the one step left open is the 15-edit rerun after the
last fix (see "Next, not built").

## In short

| | |
|---|---|
| **Does the splice work?** | Yes, on thesisd (130 pages, pdfLaTeX). |
| **For which edits?** | Since 12 Dec, ordinary one-word edits too, with the address-free digest (mode 2). With font copies matched by what they are: **13 of 15** random edits handed off, median 0.75 s against 3.09 s cold (**−76%**), all 15 PDFs byte-identical to cold. With font resources named by object (`LILIA_PDF_FONTRES=obj`, a 3-line pdfTeX patch, end of 12 Dec): **14 and 15 of 15** in three runs, median 0.59–0.64 s against 3.00–3.28 s (**−80%**), every PDF identical to the patched engine's cold compile and different from stock pdfTeX's in the `/F` names only. |
| **Before (byte digest, mode 1)** | The same 15 edits: 0 handoffs, median 2.00 s against 2.94 s (−32%, plain E2). Only a same-length word swap handed off (0.17–0.21 s). |
| **Which edits still miss?** | With stock names, 2 of 15: a font got another internal number, and stock pdfTeX writes that number into the PDF. With names by object, none for a reason of state: the one miss in two runs (edit 3497) came from a flaw in the digest (a C pointer's half read as a TeX address), fixed after; 3497 then handed off 3 times in 3. The full 15-edit rerun after that fix was stopped when #318 was paused. A miss costs what plain E2 costs (2–2.7 s). |
| **Cost** | A digest is a walk of TeX's memory, about 25 ms on thesisd. With one every 20 lines the first run takes 9.3–9.6 s instead of 3.0 s. Memory: 226 MB for 34 checkpoints (the digest's scratch arrays are mapped and unmapped, so checkpoints don't keep copies of them). Not optimised. |
| **Short documents** | C-003 (74 body lines): 0 handoffs in 15, nothing ships between the edit and the end. Checkpoints alone give 0.21 s against 0.60 s. |
| **Scope** | pdfTeX only. Research only: a local build, nothing upstream, nothing shipped. LuaTeX untried: the Lua heap may never converge. |

## How it works

1. **Every run records its state at checkpoint lines.** A run that lays checkpoint *n* also writes `<n>.dig`: a
   digest of the engine's state at that line, plus the PDF writer's position and every output file's offset.
2. **The answer to an edit at line L** resumes from the newest checkpoint before L, as in E2, but compares its own
   digest with `<n>.dig` at every checkpoint line after L.
3. **When they match**, it writes its own offsets (`handoff`) and stops (exit 42).
4. **The old run's `\end{document}` checkpoint finishes the file** (`T` command): each output file becomes the new
   run's bytes up to the handoff line plus the old run's bytes after it. Objects written after that line have
   their offsets shifted by the difference; pdfTeX then writes the fonts and the xref itself, so the PDF stays
   consistent by construction.
5. **The byte check judges.** Every PDF is compared with a cold compile of the same source. A difference counts as
   a failure.

What the digest covers (`lck_digest` in `engine/lilia-ckpt.c`): TeX's memory (both used regions), eqtb, the hash
table, the save, input and parameter stacks, the string pool, the font arrays, the PDF object table without byte
offsets, the PDF buffers, destination names, the hyphenation lists, and the program's `.data`/`.bss` without the
PDF byte offsets, the pointers of arrays that grow, the file-name buffer and the checkpoint code's own section.

## Results

### The splice, on a same-length edit

thesisd, pdfLaTeX, "test" → "data" at line 2226 (44% into the body), then back, then again
(`results/e2b-splice-thesisd.jsonl`):

| Edit | Handoff at | Body skipped | Answer | Finish | Total | Cold | Identical to cold |
|---|---|---|---|---|---|---|---|
| test → data | line 2310 | 53% | 0.081 s | 0.098 s | **0.179 s** | 2.893 s | yes (re-lay too) |
| data → test | line 2310 | 53% | 0.074 s | 0.103 s | **0.177 s** | 2.979 s | yes (re-lay too) |
| test → data | line 2310 | 53% | 0.086 s | 0.084 s | **0.170 s** | 2.763 s | yes (re-lay too) |

Median 0.177 s against 2.893 s cold: **−94%**. Setup: 34 checkpoints (`E2C` spread 32), main line 3.55 s
(cold pass 2.94 s), 243 MB for all checkpoints. "Body skipped" is the share of the body after the handoff line,
which the old run's bytes cover.

### Why ordinary edits don't match: the memory diff

`e2b-diff.py` dumps the writable memory of the old and new checkpoints after an edit and maps each differing byte
back to pdfTeX's arrays and globals (`results/e2b-diff-thesisd.jsonl` raw, `results/e2b-diff2-thesisd.jsonl` with
canonical free lists).

| Edit (thesisd) | TeX memory words differing at later checkpoints | Notes |
|---|---|---|
| "test" → "data" (same length) | 0 | Only the PDF output buffer, the log buffer and byte offsets differ: all excluded from the digest. This is the case that hands off. |
| "should" → "notwithstanding" | 28 k → 196 k bytes, growing | Raw. The same data at shifted addresses. |
| "that" → "it" | 70 k → 157 k bytes | Raw. |
| "test" → "remarkably" (canonical free lists) | 25 k – 98 k bytes, never 0 | Canonical free lists don't help: data allocated while the runs differed keeps its shifted address. |
| "should" → "data" (canonical free lists) | 22 k – 34 k bytes, never 0 | Same. |

Examples of what moved (`e2b-memwhy.py`): `\H@refstepcounter`, microtype's font list, LaTeX's mark token lists,
the free lists, and pointer globals into memory (the page tail, the destination and font lists, line-breaking
leftovers).

## The address-free digest (mode 2, 12 Dec 2026)

`LILIA_CKPT_E2B=2`. After an ordinary edit, TeX's memory holds the same lists at other addresses. Mode 2 hashes
memory by content, in the order a walk from the roots reaches it, so two states that hold the same lists hash alike
wherever their nodes sit. No canonicalisation of the free lists any more.

```mermaid
flowchart LR
  A[line n about to be read] --> Q{quiet line?}
  Q -- no --> B[blocked: no handoff here]
  Q -- yes --> W[walk mem from the roots, by node type]
  W --> U[words in use the walk did not reach: hashed with their addresses]
  U --> G[globals: raw, without walked pointers and dead scratch]
  G --> D[digest in n.dig, with the glyphs used so far]
```

- **The walk.** Roots: e-TeX's register trees and their save chain, eqtb by `eq_type` (macros, glue, shapes, boxes),
  the save stack, the contribution list, the current page and its insertion nodes, the marks, the conditional
  stack, the fonts' glue, the hyphenation exceptions, pdfTeX's token lists, `alt_rule`, and the PDF objects not
  written yet (raw objects, forms, images, outlines). Nodes are typed as `copy_node_list` types them. A pointer
  hashes as the ordinal of its target's first visit. Only the meaningful half of a word is hashed.
- **Anything unknown blocks the line:** a node type, whatsit subtype, `eq_type`, group or save-stack entry the walk
  doesn't know, a word claimed twice, a pointer into the middle of a node, article threads.
- **Quiet lines only:** outer vertical mode, no macro arguments, no token list being read, no scan or expansion in
  progress, and the C stack is `main_control → get_x_token → get_next → input_line`. The three return addresses
  are hashed too, so the place inside `main_control` counts. The functions' ranges come from the binary's own
  symbol table: **the binary must not be stripped** (`engine/rebuild-pdftex.sh`).
- **Accounting.** The words the walk claims are compared with the allocator's words in use. On thesisd it reaches
  all 1.2 million except one fixed list of 169 words that nothing points to (a colour whatsit, a box, its
  characters: it looks like a list pdfTeX loses once). Unreached words are hashed with their addresses, their
  contents and the ordinals of what they may point to, so they only match the very same words at the same places.
- **Globals** (`.data`, `.bss`) are still compared raw, without the pointers the walk hashes, the allocator's own
  variables, and a list of leftovers that are set again before they are next read (macro arguments, the line
  breaker's and the hyphenator's places, the shipped page's lists: the list is in `lck_digest`). A global that
  differs and isn't listed keeps the line from matching.
- **The PDF buffer is written out at every digest line**, in every run, so no unwritten bytes of the edited page
  sit in the state. The bytes of the file don't change.
- **Glyphs used.** A new word can use a glyph for the first time. The "glyph used" bits are kept out of the digest
  and carried in the state files: the handoff is allowed when the new run uses every glyph the old run had used by
  that line, and the finishing process takes the new run's bits. A glyph the edit removed blocks the handoff.
- **Digest lines apart from checkpoints:** `LILIA_CKPT_DIG_EVERY` (state file every k lines). The answer first
  compares five counters (fonts, strings, pool, objects, PDF memory) and walks only when they agree, at most
  `LILIA_CKPT_TRIES` times (40).

### Results (dev machine, 12 Dec, `results/e2b-af-*.jsonl`)

15 random one-word edits per document (the same edits as E2), each PDF compared byte for byte with a cold compile.

| Document | Digest | Handoffs | Median | Cold median | Identical to cold |
|---|---|---|---|---|---|
| thesisd | mode 2, every 20 lines | 8 of 15 | 0.78 s | 3.00 s | 15 of 15 (re-laid: 15) |
| thesisd | mode 1 (bytes) | 0 of 15 | 2.00 s | 2.94 s | 15 of 15 (re-laid: 15) |
| C-003 | mode 2, every 10 lines | 0 of 15 | 0.21 s | 0.60 s | 15 of 15 (re-laid: 15) |

The 7 thesisd misses: 1 changed the number of typeset lines; 2 (lines 1487 and 606, diagnosed with `e2b-why.py`)
ended with fonts in another order (the font arrays, the string pool and the hash table differ to the end); 2 near
them (lines 966 and 1055) were not diagnosed; 2 were in the last pages (lines 3964 and 4072) and took 0.34–0.44 s
anyway.

### Font copies (later on 12 Dec, `results/e2b-fonts-*.jsonl`)

With font expansion (microtype), pdfTeX makes a copy of a font for each stretch or shrink step, the first time a
line needs it (`auto_expand_font`). An edit changes which line needs which step first, so the two runs make the
same copies in another order, under other internal numbers. Four things change in mode 2:

- **A copy is known by (base font, step)**, not by its number. Copies are hashed in that order; a character, a
  ligature, a margin kern and a `\font` identifier in eqtb hash a copy's identity. A copy's widths, italic
  corrections and kerns are hashed where they sit in font memory; the rest of its record is its base's. This is
  safe because a copy's number never reaches the PDF: a copy shares its base's font object and resource name.
  **Fonts that are not copies keep their number** in the digest: that number names the font in the PDF (`/F<n>`).
- **Strings get a canonical number**: their place among the strings that are not a copy's name (the name and the
  twin `load_expand_font` leaves behind). It is used wherever the digest meets a string number: the hash table,
  the fonts' identifiers, the PDF destination names and the named destinations' objects.
- **Glyphs used are compared by PDF font object**: the union of the bits of every font that shares the object.
  That is all pdfTeX reads ("Output fonts definition" ORs a sharing font's bits into the owner at the end, and
  nothing reads them before).
- **A copy only one run has made blocks the line** (the counters differ). Allowing it would be safe for the copy
  itself but not for a font loaded after it, whose number would differ.

| Document | Handoffs | Median | Cold median | Identical to cold | First run |
|---|---|---|---|---|---|
| thesisd, every 20 lines | **13 of 15** (8 before) | 0.75 s | 3.09 s | 15 of 15 (re-laid: 15) | 9.3 s, 253 MB |
| C-003, every 10 lines | 0 of 15 | 0.25 s | 0.59 s | 15 of 15 (re-laid: 15) | 1.3 s, 118 MB |

The five new handoffs include the edit that changed the number of lines (1581) and both edits in the last pages
(3964, 4072). The two misses (606, 1055) are the case above: the new run created a copy earlier or later than the
old one, and the fonts loaded after it (`ts1-lmr12` at 606; `ec-lmr10`, `lmmi10` and others around line 2064 at
1055) are numbered one apart until the end. C-003 is unchanged: nothing ships between the edit and the end.

### Font resources named by object (end of 12 Dec, `results/e2b-fontres-*.jsonl`)

The last 2 misses were real differences under stock pdfTeX: it names a font resource `/F<internal font number>`, in
the page streams, the resource dictionaries and `\pdffontname`. A font loaded after a copy that the edit moved gets
another number, so its name differs on every later page. Renumbering at the handoff can't fix that: the old run's
pages, which the splice reuses, already carry the old names.

- **`engine/pdftex-fontres.patch`** (3 lines in `pdftex.web`, applied by `rebuild-pdftex.sh`): with
  `LILIA_PDF_FONTRES=obj`, the name is the font's PDF object number instead (`liliafontres` in `lilia-ckpt.c`).
  Without the variable the engine names fonts as stock does. The object number is fixed when the font is first
  used, in the same order in both runs, so it is the same where the internal number is not.
- **In the digest, under the switch,** fonts that are not copies are known by rank (their place among the
  non-copies), and copies are left out entirely: a copy is computed from its base alone, writes nothing of its
  own, and its glyph bits are merged into its base's object. The counters the answer compares first (fonts,
  strings, pool, font memory) count without the copies.
- **The PDF changes**, so the byte check changes too: each edit is compiled cold three ways. The patched engine's
  cold PDF is the reference (the splice must equal it byte for byte), and `fontres-same.py` checks that it differs
  from stock pdfTeX's only by the names: it maps each stock `/F<k>` to its object through the resource
  dictionaries, inflates every stream and compares object by object.
- **Unreached words (the orphan rule).** Edit 1055 then still missed on one word in a list pdfTeX had lost, whose
  pointer led to memory since freed in one run and reused in the other. Words in use that the walk didn't reach
  were hashed with the ordinals of their targets. Now, when nothing holds an unreached word's address (no reached
  word, eqtb, the save stack, nest, the input stack, PDF memory, the object table, the fonts' glue, the hyphenation
  lists or a 4-byte value in `.data`/`.bss`, directly or through other unreached words), it can never be read again
  and only its place and contents are hashed. Any unreached word something holds keeps the full rule.
- **Two flaws found on the way, fixed:** the digest's scratch arrays, freed into the heap, were rewritten by the
  main run at each digest and copied into every checkpoint (memory 253 → 424 MB; now mapped and unmapped: 226 MB).
  And the orphan rule's sweep of `.data`/`.bss` read halves of C pointers, placed at random by ASLR, as possible
  mem addresses, so the orphans could differ from run to run (edit 3497's miss). The sweep now skips the places
  the digest leaves out and any 8-byte slot holding an address mapped in the process.

| Run (thesisd, every 20 lines) | Handoffs | Median | Cold median | Identical to cold | Names only vs stock | First run |
|---|---|---|---|---|---|---|
| names by object, orphan rule | **15 of 15** | 0.64 s | 3.07 s | 15 of 15 (re-laid: 15) | 15 of 15 | 9.5 s, 424 MB |
| the same, scratch arrays mapped (run 1) | 14 of 15 | 0.59 s | 3.00 s | 15 of 15 (re-laid: 15) | 15 of 15 | 9.6 s, 226 MB |
| the same (run 2) | 14 of 15 | 0.63 s | 3.28 s | 15 of 15 (re-laid: 15) | 15 of 15 | 9.5 s, 226 MB |
| stock names, same engine | 13 of 15 | 0.65 s | 2.95 s | 15 of 15 (re-laid: 15) | (stock) | 9.4 s, 226 MB |
| C-003, names by object, every 10 lines | 0 of 15 | 0.34 s | 0.63 s | 15 of 15 (re-laid: 15) | 15 of 15 | 1.4 s, 116 MB |

The handoffs took 0.28–1.51 s. The miss in runs 1 and 2 is edit 3497 (the pointer flaw above). After the fix,
edits 3497 and 1055 were run alone three times: both handed off every time (3540 and 1105), identical to cold
(`results/e2b-fontres-repeat.jsonl`). The full 15-edit rerun after the fix was not done: #318 was paused for Typst on
12 Dec.

### Judgments the byte check can't prove in general

The byte check covers the 30 edits above, not every document. These are choices, written here so they can be
challenged:

- the leftovers list (dead pointers and scratch) was built from what differed on thesisd and reasoned from
  `pdftex.web` (each is set again before it is read), not proven;
- an annotation's and a destination's pointer in the object table are treated as used only while their page ships;
- `best_page_break`, `prev_tail` and `save_tail` count only while they point into a list the walk met;
- fields a node type never sets (a destination's rule unless `fitr`, its zoom unless `xyz`, an annotation's fourth
  word) are not hashed;
- TeX's behaviour is assumed not to depend on addresses in mem;
- a copy's number is assumed never to reach the PDF or TeX's behaviour except through the places hashed by identity
  (checked in `pdftex.web` for the resource names, the font objects and the glyph bits, not for every reader);
- only a copy's font record is assumed to point at its name string (every copy's name maps to one marker);
- under `LILIA_PDF_FONTRES=obj`: a copy is assumed to be fully determined by its base and its step (it is left out
  of the digest), and the object number assumed to be the only font number that reaches the PDF;
- the orphan rule assumes the roots listed there are every place TeX reads a mem address from; a 4-byte global equal
  to an address counts as holding it, but two 4-byte globals that together spell a mapped address are skipped.

### Next, not built

- The 15-edit reruns after the pointer fix (thesisd twice, C-003, stock names), stopped on 12 Dec.
- Names by object changes the PDF (the `/F` names): fine for a client that only ever shows its own output, but it
  would need a decision before anything ships.
- The digest's cost: most of the 1.2 million words are the format's macros, which never change; hash them once per
  checkpoint lineage, or compute digests in a forked child.
- Edits that add or remove source lines (line numbers shift: out of scope so far).

## What isn't tested

- More than two documents; documents with floats, footnotes split across pages, alignments open across lines,
  article threads (the last two block by design).
- Edits other than one word replaced on a line: several lines, added or removed lines, math, headings.
- LuaLaTeX, XeLaTeX.
- Documents with a second pass after the edit (the splice is pass 1 only; pass 2 runs as in E2).
- A stripped binary, or another build of pdfTeX (the eqtb positions and command codes in the walk are this build's:
  TeX Live 2026.1).
- Anything on a server: production can't use checkpoints (memory per open document, a patched TeX to maintain);
  they fit an installed client.

## Files and how to rerun

| File | What |
|---|---|
| `engine/lilia-ckpt.c` | E2's checkpoint code plus E2b: digest, state files, handoff, transplant (`T` command), memory dump (`D`). Replaces `../tex-e2/engine/lilia-ckpt.c`; the patch to `texmfmp.c` is E2's, unchanged. |
| `e2b.py` | The harness: edits, answers, handoff, finish, re-lay, byte check against cold. Uses `../tex-e2/e2a.py` and `e2c.py`. |
| `e2b-diff.py` | The memory diff after an edit (needs the unstripped `pdftex.debug` next to it). |
| `engine/rebuild-pdftex.sh` | Rebuilds only pdftex after a change to `lilia-ckpt.c` and installs it unstripped (mode 2 needs the symbols). |
| `e2b-why.py`, `e2b-memwhy.py` | Why a digest didn't match: by region and symbol, and by memory word and owning macro. `LILIA_CKPT_PIECES=4` names single globals. |
| `engine/pdftex-fontres.patch`, `fontres-same.py` | Font resources named by object, and the check that a PDF differs from stock's by those names only. |
| `results/` | The runs above. |

```bash
cp tools/research/tex-e2b/engine/lilia-ckpt.c tools/research/tex-e2/engine/lilia-ckpt.c
# then build and install as in ../tex-e2/README.md (engine/build-in-docker.sh, make-engines.sh)
E2B_EDITS='[[2225,"test","data"],[2225,"data","test"],[2225,"test","data"]]' \
  python3 tools/research/tex-e2b/e2b.py thesisd.tex 3 pdflatex
```

```bash
# mode 2: the address-free digest, a state file every 20 lines, 15 random edits
engine/rebuild-pdftex.sh <build-dir> <tree-dir>
E2B_MODE=2 E2B_DIG_EVERY=20 python3 tools/research/tex-e2b/e2b.py thesisd.tex 15 pdflatex
```

Environment: as E2 (`E2C_BIN`, `E2_WORK`, `E2_CPUS`), plus `E2B_MODE` (1 bytes, 2 address-free), `E2B_DIG_EVERY`,
`E2B_FONTRES=obj` (font resources named by object, and the three-way cold check),
`E2B_EDITS` (forced edits), `E2B_KEEP` (keep the state files), `LILIA_CKPT_DEBUG` (the answer writes its own state
files to compare), `LILIA_CKPT_TRACE` (objects, nodes, fonts, destination names and per-font hashes in the state
files; 2 adds eqtb), `LILIA_CKPT_STRS=<n>` (with the trace: strings from number n), `LILIA_CKPT_UNCLAIMED`
(the words the walk did not reach, and who points at them), `LILIA_CKPT_TRIES`.
