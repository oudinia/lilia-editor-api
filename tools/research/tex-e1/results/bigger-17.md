### E1 on 17 bigger documents (C-003, E-033, 15 Lilia exports): 17 files, 17 compile with LuaLaTeX

| Measure | Result |
|---|---|
| M1 passive (PDF byte-identical with and without the recorder, recorder build OK) | 17 / 17 |
| Recorder errors caught by pcall (all runs) | 0 |
| M2 overhead on pass 2 (median, p90, max) | +23.8%, +58.2%, +63.9% |
| M2 pass 2 without recorder (median) | 2.59 s |
| M2 split of pass 2 (median share) | start 23%, preamble 32%, begindocument 3%, body 35%, end 2% |
| M3 edits run (5 per file with a body paragraph) | 80 ok, 0 edited build failed, 1 files with no candidate |
| M3 paragraphs changed per edit | 1: 79, 8: 1 |
| M3 share of pages unchanged (median, min) | 86%, 0% |
| M3 documents with more than one page | 17 of 17 (max 130 pages); 80 edits there |
| M3 on multi-page documents: changed pages per edit | 1: 77, 3: 1, 15: 2 |
| M4 keys seen (hlist + settings) | 3805 |
| M4 conflicts: same key, different line content | 0 |
| M4 conflicts: same key, different full result (glue and penalties between lines) | 1209 |
| M4 conflicts with the context in the key (3895 keys) | 0 |

M4 full conflicts: thesisd.lilia (480), a1-amsart-e21dd5c1.lilia (204), csDS-2467aefd.lilia (42), quantph-b07c3322.lilia (300), statML-41a7c92a.lilia (44), mathCO-7a732fb9.lilia (6), after-fixes.lilia (7), paper-f17e667a.lilia (6), a3-lilia (31), 22998zip-165abc02.lilia (31), ieee-8e80ddde.lilia (13), acm-23045283.lilia (24), 01-ieee-lilia (1), final.lilia (20)
