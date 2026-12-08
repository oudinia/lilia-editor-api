| Case | Engine | Edits | Cold (median) | Checkpoint (median) | vs cold | Identical PDFs (timed / re-lay) | 2nd pass | Edit position (median) | Checkpoints | PSS (max) |
|---|---|---|---|---|---|---|---|---|---|---|
| E-033 | pdflatex | 15 | 2.924 s | 1.744 s | **-40%** | 15/15 / 15/15 | 15 | 60% | 35 | 154 MB |
| E-033 | lualatex | 15 | 5.095 s | 2.101 s | **-59%** | 15/15 / 15/15 | 15 | 60% | 35 | 260 MB |
| thesisd | pdflatex | 14 | 2.853 s | 1.830 s | **-36%** | 14/14 / 14/14 | 0 | 24% | 34 | 219 MB |
| thesisd (edits that reflow) | pdflatex | 1 | 2.912 s | 1.930 s | **-34%** | 1/1 / 1/1 | 0 | 28% | 34 | 219 MB |
| thesisd | lualatex | 14 | 4.449 s | 2.530 s | **-43%** | 14/14 / 14/14 | 0 | 24% | 34 | 414 MB |
| thesisd (edits that reflow) | lualatex | 1 | 4.567 s | 2.347 s | **-49%** | 1/1 / 1/1 | 0 | 28% | 34 | 413 MB |
| C-003 | pdflatex | 14 | 0.578 s | 0.119 s | **-79%** | 14/14 / 14/14 | 0 | 56% | 38 | 115 MB |
| C-003 (edits that reflow) | pdflatex | 1 | 0.600 s | 0.197 s | **-67%** | 1/1 / 1/1 | 0 | 10% | 38 | 114 MB |
| C-003 | lualatex | 14 | 1.585 s | 0.254 s | **-84%** | 14/14 / 14/14 | 0 | 56% | 38 | 214 MB |
| C-003 (edits that reflow) | lualatex | 1 | 1.626 s | 0.332 s | **-80%** | 1/1 / 1/1 | 0 | 10% | 38 | 214 MB |
| F-040 | lualatex | 15 | 2.174 s | 0.328 s | **-85%** | 15/15 / 15/15 | 0 | 78% | 10 | 230 MB |
| F-038 | lualatex | 15 | 2.434 s | 0.439 s | **-82%** | 15/15 / 15/15 | 0 | 78% | 10 | 328 MB |
| C-003 | pdflatex (inline laying) | 14 | 0.571 s | 0.179 s | **-69%** | 14/14 | 0 | 56% | 38 | 115 MB |
| C-003 (edits that reflow) | pdflatex (inline laying) | 1 | 0.577 s | 0.292 s | **-49%** | 1/1 | 0 | 10% | 38 | 114 MB |

**Two-pass edits: where the checkpoint time goes**

| Case | Engine | Pass 1 from the nearest checkpoint | Pass 2 from \begin{document} | Cold, 2 passes |
|---|---|---|---|---|
| E-033 | pdflatex | 0.541 s | 1.193 s | 2.924 s |
| E-033 | lualatex | 0.634 s | 1.440 s | 5.095 s |

**Long document: time against edit position (one pass)**

| Engine | Position | Edits | Checkpoint (median) | Cold (median) | vs cold |
|---|---|---|---|---|---|
| pdflatex | 0–25% | 7 | 2.126 s | 2.810 s | -24% |
| pdflatex | 25–50% | 4 | 1.805 s | 2.891 s | -38% |
| pdflatex | 50–75% | 1 | 1.197 s | 2.988 s | -60% |
| pdflatex | 75–100% | 3 | 0.373 s | 2.849 s | -87% |
| lualatex | 0–25% | 7 | 2.730 s | 4.521 s | -40% |
| lualatex | 25–50% | 4 | 2.297 s | 4.440 s | -48% |
| lualatex | 50–75% | 1 | 1.499 s | 4.392 s | -66% |
| lualatex | 75–100% | 3 | 0.610 s | 4.425 s | -86% |

**Main line** (the previous version's compile, laying the checkpoints) against one stock cold pass:

| Case | Engine | Cold pass | Main line | Checkpoints | PSS |
|---|---|---|---|---|---|
| E-033 | pdflatex | 1.405 s | 2.037 s | 35 | 154 MB |
| E-033 | lualatex | 2.564 s | 3.215 s | 35 | 260 MB |
| thesisd | pdflatex | 2.844 s | 3.353 s | 34 | 218 MB |
| thesisd | lualatex | 4.562 s | 5.309 s | 34 | 413 MB |
| C-003 | pdflatex | 0.557 s | 0.756 s | 38 | 114 MB |
| C-003 | lualatex | 1.568 s | 1.982 s | 38 | 214 MB |
| F-040 | lualatex | 2.083 s | 2.416 s | 10 | 230 MB |
| F-038 | lualatex | 2.438 s | 2.729 s | 10 | 328 MB |
| C-003 | pdflatex | 0.530 s | 0.681 s | 38 | 114 MB |
