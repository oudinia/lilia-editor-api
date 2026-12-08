### E1 on the 68 bootcamp files: 68 files, 68 compile with LuaLaTeX

| Measure | Result |
|---|---|
| M1 passive (PDF byte-identical with and without the recorder, recorder build OK) | 68 / 68 |
| Recorder errors caught by pcall (all runs) | 0 |
| M2 overhead on pass 2 (median, p90, max) | +4.7%, +16.4%, +82.9% |
| M2 pass 2 without recorder (median) | 0.93 s |
| M2 split of pass 2 (median share) | start 71%, preamble 9%, begindocument 1%, body 4%, end 10% |
| M3 edits run (5 per file with a body paragraph) | 145 ok, 0 edited build failed, 39 files with no candidate |
| M3 paragraphs changed per edit | 1: 145 |
| M3 share of pages unchanged (median, min) | 0%, 0% |
| M3 documents with more than one page | 24 of 68 (max 4 pages); 30 edits there |
| M3 on multi-page documents: changed pages per edit | 0: 10, 1: 20 |
| M4 keys seen (hlist + settings) | 753 |
| M4 conflicts: same key, different line content | 0 |
| M4 conflicts: same key, different full result (glue and penalties between lines) | 39 |
| M4 conflicts with the context in the key (768 keys) | 0 |

M4 full conflicts: macros_foreach_L81 (10), macros_optional_args_L78 (1), macros_variables_L75 (1), math_equations_align_L50 (24), math_theorems_L54 (2), refs_footnotes_links_L35 (1)
