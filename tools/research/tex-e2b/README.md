# #318 E2b: reuse the old run's pages after an edit (parked, 8 Dec 2026)

Research only. A local pdfTeX build (TeX Live untouched, nothing upstream, nothing shipped). It builds on E2
(`../tex-e2`, PR #787): checkpoints forked at line boundaries, so a compile resumes from the last checkpoint
before the edit. E2 still typesets everything after the edit again. E2b tries to stop early: once the new run's
state matches the old run's, the old run's pages are reused.

**Parked** on 8 Dec at Oussama's request, so a deliverable can come first. This branch holds the work as it stood.
No more engine work is planned on it until then.

## In short

| | |
|---|---|
| **Does the splice work?** | Yes, on thesisd (130 pages, pdfLaTeX): 0.17–0.18 s against 2.8–3.0 s cold (**−94%**), 3 of 3 PDFs byte-identical to cold, re-laid checkpoints too. |
| **For which edits?** | Only edits that leave TeX's memory byte-identical afterwards: in practice, swapping a word for one of the same length that doesn't move anything. |
| **Why not ordinary edits?** | After an ordinary edit, TeX's memory holds the same data at other addresses. The edited paragraph took a different number of memory words, so everything allocated after it sits a few words away. A byte digest never matches again. |
| **What would fix it** | An address-free digest of TeX's memory (designed below, not built). |
| **Cost today** | Each checkpoint line computes a digest. With the free lists canonicalised (needed for the byte digest), the main line went from 0.76 s to 1.24 s and memory from 115 MB to 214 MB on C-003, because the canonicalisation writes to shared pages. The address-free digest wouldn't need that step. |
| **Scope** | pdfTeX only. LuaTeX untried: the Lua heap may never converge. |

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

## The next step, designed but not built: an address-free digest

Hash TeX's memory by content, in traversal order from its roots, so that two states that hold the same lists hash
alike wherever their nodes sit:

- **Roots:** eqtb by type (macros, glue, shapes, boxes), the save, input and parameter stacks, the page and
  contribution lists and the page's insertion nodes, the current marks, the conditional stack, the e-TeX register
  trees and their save chain, the PDF lists, the fonts' glue, the hyphenation lists.
- **Nodes** are typed from the root that reaches them (pdfTeX's node and whatsit layouts are in the notes of the
  conversation; `copy_node_list` lists them) and numbered in the order they are reached. A pointer hashes as that
  number. Only the meaningful half of each word is hashed: the other half holds leftovers.
- **Anything unrecognised blocks the handoff** (an unknown node type, a busy alignment, a token list being read),
  so an unknown structure can stop a reuse but not fake one.
- **Only at quiet lines:** outer vertical mode, no macro or argument scanning in progress.
- **Pointer globals:** live ones (the page tail, the best page break, the last glue) hash as their node's number;
  line-breaking and packaging leftovers are left out. The PDF object table's annotation and destination pointers
  hash only as set or unset.
- **No canonicalisation needed**, so no extra page writes: the main line's cost goes back to a traversal per
  digest line.
- **Digests at more lines than checkpoints:** the answer can only hand off where the old run wrote a digest, so
  digests every few quiet lines, separate from the 8 checkpoints.

## What isn't tested

- Ordinary edits: none hands off with the byte digest (3 tried on thesisd, C-003 tried: no handoff, all PDFs
  identical through the plain E2 path).
- LuaLaTeX, XeLaTeX.
- Documents with a second pass after the edit (the splice is pass 1 only; pass 2 runs as in E2).
- Anything on a server: production can't use checkpoints (memory per open document, a patched TeX to maintain);
  they fit an installed client.

## Files and how to rerun

| File | What |
|---|---|
| `engine/lilia-ckpt.c` | E2's checkpoint code plus E2b: digest, state files, handoff, transplant (`T` command), memory dump (`D`). Replaces `../tex-e2/engine/lilia-ckpt.c`; the patch to `texmfmp.c` is E2's, unchanged. |
| `e2b.py` | The harness: edits, answers, handoff, finish, re-lay, byte check against cold. Uses `../tex-e2/e2a.py` and `e2c.py`. |
| `e2b-diff.py` | The memory diff after an edit (needs the unstripped `pdftex.debug` next to it). |
| `e2b-why.py`, `e2b-memwhy.py` | Why a digest didn't match: by region and symbol, and by memory word and owning macro. |
| `results/` | The runs above. |

```bash
cp tools/research/tex-e2b/engine/lilia-ckpt.c tools/research/tex-e2/engine/lilia-ckpt.c
# then build and install as in ../tex-e2/README.md (engine/build-in-docker.sh, make-engines.sh)
E2B_EDITS='[[2225,"test","data"],[2225,"data","test"],[2225,"test","data"]]' \
  python3 tools/research/tex-e2b/e2b.py thesisd.tex 3 pdflatex
```

Environment: as E2 (`E2C_BIN`, `E2_WORK`, `E2_CPUS`), plus `E2B_EDITS` (forced edits), `E2B_KEEP` (keep the
state files), `LILIA_CKPT_DEBUG` (the answer writes its own state files to compare).
