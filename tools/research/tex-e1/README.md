# #318 E1: a passive LuaLaTeX recorder, and how local an edit is

Research only (8 Dec 2026, Omar, from the #318 engine-side brief, lilia-docs `1e65ea9` / `1a3a4e4`). No API code uses or
refers to anything here. It answers one question before anyone builds an incremental compiler (E2): **after a one-word
edit, how much of a document's typesetting could be reused, and is the cache key complete?**

## What's here

| File | What it does |
|---|---|
| `recorder.lua` | The recorder. Loaded without touching the document: `lualatex -jobname=doc '\directlua{dofile("recorder.lua")}\input{doc.tex}'`. Every callback hands back what it got, and its body runs under `pcall`. At the end of the run it writes `doc.e1trace.json`. |
| `run1.sh` | One build: a clean folder at a fixed path, two LuaLaTeX passes, `SOURCE_DATE_EPOCH=0 FORCE_SOURCE_DATE=1`, with or without the recorder. Writes the PDF, the trace and `rc pass1 pass2`. |
| `e1.py` | The harness. For each `.tex`: builds plain and with the recorder (M1, M2), makes 5 seeded one-word edits in body paragraphs and builds each (M3), and collects every paragraph key (M4). One JSON line per file. |
| `summary.py` | Turns an `e1.py` run into the M1–M4 table. |
| `reflow.py` | Per edit: did the paragraph keep its line count, how many pages changed, and did the page breaks after it move. |
| `export-cases.py` | Makes sweep cases (C-003, E-033) on a **dev** API (127.0.0.1:5001) and saves their LaTeX. It asserts it never points at the test copy (5041). |
| `results/` | The tables from 8 Dec. |
| `samples/` | Four traces: C-003 and one of its edits, and two bootcamp files. |

```bash
export PATH=$HOME/texlive/current/bin/x86_64-linux:$PATH
E1_JOBS=4 python3 e1.py out/boot.jsonl ~/workspace/lilia/research-corpus/bootcamp-68/corpus/main_tex_files
python3 summary.py out/boot.jsonl "the 68 bootcamp files"
python3 reflow.py out/boot.jsonl
```
`E1_WORK` (default `/tmp/e1w`) is where the builds run. Each file keeps the same folder, so the PDF `/ID` matches.
`E1_OUT` (default `./out`) is where PDFs, traces and edited sources go.

## The trace

| Key | What |
|---|---|
| `files` | every file TeX opened (`start_file`), in order |
| `lines` | each input line of the document's own files: file, line number, length. TeX tree files only get counts (`linecounts`) |
| `paras` | per paragraph: `from`/`to` (its input lines), `group`, `before` (md5 of the hlist before line breaking), `settings` (md5 of everything the line breaker reads: hsize, parshape, skips, tolerance, penalties, protrusion, language…), `context` (md5 of `prevdepth` of the list above, `prevgraf`, the display penalties), `after` (md5 of the broken result), `lines` (md5 of each line's content), `t` |
| `pages` | per shipped page (LaTeX's `shipout/before` hook): md5 of the box, the line hashes found in it, `t` |
| `marks` | wall-clock times at load, `begindocument`, end of the preamble, `enddocument`, `afterlastpage`, `stop_run` |
| `errors` | how many callback errors `pcall` caught, and the first five (0 in every run on 8 Dec) |
| `unreadable` | key names that read as nothing when the recorder loads. A typo there would otherwise hash the same constant for every paragraph. Must be empty |

The md5 is over a plain serialisation of each node list: ids, subtypes, characters, fonts, offsets, expansion,
dimensions, glue, kerns, penalties, discretionaries, maths, rules, inserts, dirs. Nested boxes are included.

## Results (8 Dec 2026, LuaLaTeX 1.24, TeX Live 2026, 4 files at a time)

| Measure | Bootcamp (68) | Bigger documents (17) |
|---|---|---|
| **M1** PDF byte-identical with and without the recorder | **68 / 68** | **17 / 17** |
| Recorder errors caught by `pcall` | 0 | 0 |
| **M2** recorder overhead on pass 2 (median, p90) | +5%, +16% | +27%, +43% |
| **M2** pass 2 without the recorder (median) | 0.93 s | 2.51 s |
| **M2** split (start / preamble / begin / body / end) | 71 / 9 / 1 / 4 / 10 % | 22 / 32 / 3 / 37 / 2 % |
| **M3** paragraphs changed per edit | 1 in all 145 | 1 in 79 of 80 |
| **M3** share of pages unchanged (median) | n/a: mostly 1 page | **86%** |
| **M4** same key, different line content | 0 | 0 |
| **M4** same key, different full result | 39 | 1,209 |
| **M4** with `context` in the key | **0** | **0** (3,895 keys) |

Bigger documents: C-003 and E-033 (made from the sweep plan on a dev API), plus the 15 largest Lilia exports in the
launch-bot outbox that compile (`results/bigger-17-files.txt`), from 3 to 130 pages.

**C-003**, for the 0.24 s goal: pass 2 takes 1.51 s without the recorder. With it: start 0.68 s, preamble 0.91 s,
`\begin{document}` 0.09 s, body 0.21 s. It has 2 pages, and every edit changed 1. Reuse alone can save at most part
of a 0.2 s body: the time is in process start and the preamble, which is E2's job.

**Reflow** (`results/bigger-17-reflow.md`): 76 of 80 edits kept the paragraph's line count and changed exactly one
page. Of the 4 that changed it, 2 were absorbed (all breaks in place). In the other 2 (statML, a line lost on page 1),
every break from page 3 to the end moved and never lined up again, though every other paragraph's lines stayed
identical. So a page cache needs the page builder's state at the start of each page, not just the box hash. After a
line-count change it has to rebuild pages up to the next point where a page starts at the same line in the same state
(a forced break, or the end). The paragraph lines are reused either way.

## Traps (for E2 and anyone writing a recorder)

1. **Reading a whatsit's `data` field isn't passive.** On hyperref's late_lua and literal nodes it turns the stored
   token list into a string. Pass 2 then fails with `Use of \@BOOKMARK doesn't match its definition` (rc 1), even
   though the PDF can still come out identical. The fingerprint keeps only the whatsit's subtype.
2. **The key `hlist + settings` is complete for the lines' content, not for the full result.** The glue and penalties
   between the lines also depend on `prevdepth` above, `prevgraf` (a paragraph resumed after a display) and the display
   penalties. A cache can store the lines under the short key and redo the interline glue, or use the full key.
3. **The PDF `/ID` comes from the output path.** Build both versions in the same folder path.
4. **A callback that throws can change the PDF silently** (Zayd's trap). Every body runs under `pcall`, and the trace
   counts what was caught.
5. **Check every key name.** `tex.<name>` gives nil for a misspelt parameter, and `tex.get(name)` gives back the name
   itself, so under `pcall` a typo just hashes a constant. Zayd found `adjdemerts` (for `adjdemerits`) in review. The
   penalty arrays (`interlinepenalties`, `clubpenalties`, `widowpenalties`, `displaywidowpenalties`) can't be read as
   `tex.<name>` at all, only with `tex.get`. The recorder now lists unreadable names in the trace.
6. `tex.jobname` is empty when the recorder loads from the command line. The trace is written at `stop_run`, when it
   is set.
7. **Not everything typeset is shipped.** The 10 bootcamp edits that changed a paragraph but no page are exam solutions
   the class typesets and then discards.

## Limits

- **Whatsit contents aren't hashed**, only their subtype (trap 1). Two paragraphs that differ only in a colour literal,
  a link target or a `\special` get the same key and the same "after" hash, so M4's 0 doesn't cover that case. Any reuse
  built on this key (E2b) must keep an end-to-end check on every compile: the PDF from reuse is byte-identical to the
  cold PDF, or the compile falls back to cold.

- The M2 split is measured with the recorder on, so the body share is inflated, mostly by hashing. The overhead is the
  recorder's own, and it wouldn't be in a real compile.
- Timings are 4 builds at a time on the dev machine: good for comparing the two runs of a file, rough as absolutes.
- e1.py skips any line with `$`, so in C-003 (whose paragraphs all have inline maths) every edit fell in its quote or
  lemma line. E2's harness edits words outside the maths too.
- Edits are one word swapped for another (seeded), in plain body text only. Words inside arguments, options, maths,
  verbatim or tables are skipped, so 39 bootcamp files have no candidate.
- LuaLaTeX only. pdfLaTeX (production's engine) has no Lua callbacks, so none of this can be watched there.
