| Case | Engine | Edits | Cold (median) | Checkpoint (median) | vs cold | Re-lay after it (median) | Identical PDFs (timed / re-lay) | 2nd pass | Edit position (median) | Checkpoints | PSS (max) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| C-003 | lualatex, 16 checkpoints | 14 | 1.492 s | 0.229 s | **-85%** | 0.290 s | 14/14 / 14/14 | 0 | 56% | 20 | 209 MB |
| C-003 (edits that reflow) | lualatex, 16 checkpoints | 1 | 1.499 s | 0.264 s | **-82%** | 0.412 s | 1/1 / 1/1 | 0 | 10% | 20 | 209 MB |
| C-003 | lualatex, 8 checkpoints | 14 | 1.523 s | 0.236 s | **-84%** | 0.276 s | 14/14 / 14/14 | 0 | 56% | 10 | 204 MB |
| C-003 (edits that reflow) | lualatex, 8 checkpoints | 1 | 1.604 s | 0.377 s | **-77%** | 0.466 s | 1/1 / 1/1 | 0 | 10% | 10 | 203 MB |
| C-003 | lualatex | 14 | 1.585 s | 0.254 s | **-84%** | 0.353 s | 14/14 / 14/14 | 0 | 56% | 38 | 214 MB |
| C-003 (edits that reflow) | lualatex | 1 | 1.626 s | 0.332 s | **-80%** | 0.580 s | 1/1 / 1/1 | 0 | 10% | 38 | 214 MB |
| C-003 | pdflatex (inline laying) | 14 | 0.571 s | 0.179 s | **-69%** | – | 14/14 | 0 | 56% | 38 | 115 MB |
| C-003 (edits that reflow) | pdflatex (inline laying) | 1 | 0.577 s | 0.292 s | **-49%** | – | 1/1 | 0 | 10% | 38 | 114 MB |
| C-003 | pdflatex, 16 checkpoints | 14 | 0.519 s | 0.104 s | **-80%** | 0.135 s | 14/14 / 14/14 | 0 | 56% | 20 | 101 MB |
| C-003 (edits that reflow) | pdflatex, 16 checkpoints | 1 | 0.519 s | 0.125 s | **-76%** | 0.170 s | 1/1 / 1/1 | 0 | 10% | 20 | 101 MB |
| C-003 | pdflatex, 8 checkpoints | 14 | 0.557 s | 0.102 s | **-82%** | 0.118 s | 14/14 / 14/14 | 0 | 56% | 10 | 87 MB |
| C-003 (edits that reflow) | pdflatex, 8 checkpoints | 1 | 0.589 s | 0.231 s | **-61%** | 0.266 s | 1/1 / 1/1 | 0 | 10% | 10 | 86 MB |
| C-003 | pdflatex | 14 | 0.578 s | 0.119 s | **-79%** | 0.210 s | 14/14 / 14/14 | 0 | 56% | 38 | 115 MB |
| C-003 (edits that reflow) | pdflatex | 1 | 0.600 s | 0.197 s | **-67%** | 0.260 s | 1/1 / 1/1 | 0 | 10% | 38 | 114 MB |
| E-033 | lualatex | 15 | 5.095 s | 2.101 s | **-59%** | 1.852 s | 15/15 / 15/15 | 15 | 60% | 35 | 260 MB |
| E-033 | pdflatex | 15 | 2.924 s | 1.744 s | **-40%** | 1.522 s | 15/15 / 15/15 | 15 | 60% | 35 | 154 MB |
| F-038 | lualatex | 15 | 2.434 s | 0.439 s | **-82%** | 0.475 s | 15/15 / 15/15 | 0 | 78% | 10 | 328 MB |
| F-040 | lualatex | 15 | 2.174 s | 0.328 s | **-85%** | 0.330 s | 15/15 / 15/15 | 0 | 78% | 10 | 230 MB |
| thesisd | lualatex, 16 checkpoints | 14 | 3.901 s | 2.187 s | **-44%** | 2.405 s | 14/14 / 14/14 | 0 | 24% | 18 | 303 MB |
| thesisd (edits that reflow) | lualatex, 16 checkpoints | 1 | 3.870 s | 2.096 s | **-46%** | 2.298 s | 1/1 / 1/1 | 0 | 28% | 18 | 303 MB |
| thesisd | lualatex, 8 checkpoints | 14 | 4.208 s | 2.398 s | **-43%** | 2.514 s | 14/14 / 14/14 | 0 | 24% | 10 | 278 MB |
| thesisd (edits that reflow) | lualatex, 8 checkpoints | 1 | 4.145 s | 2.035 s | **-51%** | 2.071 s | 1/1 / 1/1 | 0 | 28% | 10 | 277 MB |
| thesisd | lualatex | 14 | 4.449 s | 2.530 s | **-43%** | 2.838 s | 14/14 / 14/14 | 0 | 24% | 34 | 414 MB |
| thesisd (edits that reflow) | lualatex | 1 | 4.567 s | 2.347 s | **-49%** | 2.860 s | 1/1 / 1/1 | 0 | 28% | 34 | 413 MB |
| thesisd | pdflatex, 16 checkpoints | 14 | 2.522 s | 1.713 s | **-32%** | 1.864 s | 14/14 / 14/14 | 0 | 24% | 18 | 145 MB |
| thesisd (edits that reflow) | pdflatex, 16 checkpoints | 1 | 2.581 s | 1.707 s | **-34%** | 1.912 s | 1/1 / 1/1 | 0 | 28% | 18 | 145 MB |
| thesisd | pdflatex, 8 checkpoints | 14 | 2.717 s | 1.901 s | **-30%** | 2.014 s | 14/14 / 14/14 | 0 | 24% | 10 | 108 MB |
| thesisd (edits that reflow) | pdflatex, 8 checkpoints | 1 | 2.625 s | 1.648 s | **-37%** | 1.829 s | 1/1 / 1/1 | 0 | 28% | 10 | 107 MB |
| thesisd | pdflatex | 14 | 2.853 s | 1.830 s | **-36%** | 2.210 s | 14/14 / 14/14 | 0 | 24% | 34 | 219 MB |
| thesisd (edits that reflow) | pdflatex | 1 | 2.912 s | 1.930 s | **-34%** | 2.156 s | 1/1 / 1/1 | 0 | 28% | 34 | 219 MB |

**Two-pass edits: where the checkpoint time goes**

| Case | Engine | Pass 1 from the nearest checkpoint | Pass 2 from \begin{document} | Cold, 2 passes |
|---|---|---|---|---|
| E-033 | lualatex | 0.634 s | 1.440 s | 5.095 s |
| E-033 | pdflatex | 0.541 s | 1.193 s | 2.924 s |

**Long document: time against edit position (one pass)**

| Engine | Position | Edits | Checkpoint (median) | Cold (median) | vs cold |
|---|---|---|---|---|---|
| lualatex | 0–25% | 7 | 2.463 s | 3.911 s | -37% |
| lualatex | 25–50% | 4 | 1.992 s | 3.935 s | -49% |
| lualatex | 50–75% | 1 | 1.432 s | 3.891 s | -63% |
| lualatex | 75–100% | 3 | 0.446 s | 3.740 s | -88% |
| lualatex | 0–25% | 7 | 2.606 s | 4.226 s | -38% |
| lualatex | 25–50% | 4 | 2.128 s | 4.410 s | -52% |
| lualatex | 50–75% | 1 | 1.627 s | 4.190 s | -61% |
| lualatex | 75–100% | 3 | 0.532 s | 3.853 s | -86% |
| lualatex | 0–25% | 7 | 2.730 s | 4.521 s | -40% |
| lualatex | 25–50% | 4 | 2.297 s | 4.440 s | -48% |
| lualatex | 50–75% | 1 | 1.499 s | 4.392 s | -66% |
| lualatex | 75–100% | 3 | 0.610 s | 4.425 s | -86% |
| pdflatex | 0–25% | 7 | 1.915 s | 2.504 s | -24% |
| pdflatex | 25–50% | 4 | 1.588 s | 2.572 s | -38% |
| pdflatex | 50–75% | 1 | 1.023 s | 2.433 s | -58% |
| pdflatex | 75–100% | 3 | 0.342 s | 2.555 s | -87% |
| pdflatex | 0–25% | 7 | 2.136 s | 2.640 s | -19% |
| pdflatex | 25–50% | 4 | 1.741 s | 2.735 s | -36% |
| pdflatex | 50–75% | 1 | 1.401 s | 2.728 s | -49% |
| pdflatex | 75–100% | 3 | 0.342 s | 2.710 s | -87% |
| pdflatex | 0–25% | 7 | 2.126 s | 2.810 s | -24% |
| pdflatex | 25–50% | 4 | 1.805 s | 2.891 s | -38% |
| pdflatex | 50–75% | 1 | 1.197 s | 2.988 s | -60% |
| pdflatex | 75–100% | 3 | 0.373 s | 2.849 s | -87% |

**Main line** (the previous version's compile, laying the checkpoints) against one stock cold pass:

| Case | Engine | Cold pass | Main line | Checkpoints | PSS |
|---|---|---|---|---|---|
| C-003 | lualatex | 1.509 s | 1.780 s | 20 | 209 MB |
| C-003 | lualatex | 1.601 s | 1.795 s | 10 | 203 MB |
| C-003 | lualatex | 1.568 s | 1.982 s | 38 | 214 MB |
| C-003 | pdflatex | 0.530 s | 0.681 s | 38 | 114 MB |
| C-003 | pdflatex | 0.504 s | 0.665 s | 20 | 101 MB |
| C-003 | pdflatex | 0.572 s | 0.676 s | 10 | 87 MB |
| C-003 | pdflatex | 0.557 s | 0.756 s | 38 | 114 MB |
| E-033 | lualatex | 2.564 s | 3.215 s | 35 | 260 MB |
| E-033 | pdflatex | 1.405 s | 2.037 s | 35 | 154 MB |
| F-038 | lualatex | 2.438 s | 2.729 s | 10 | 328 MB |
| F-040 | lualatex | 2.083 s | 2.416 s | 10 | 230 MB |
| thesisd | lualatex | 3.738 s | 4.312 s | 18 | 303 MB |
| thesisd | lualatex | 4.442 s | 4.776 s | 10 | 277 MB |
| thesisd | lualatex | 4.562 s | 5.309 s | 34 | 413 MB |
| thesisd | pdflatex | 2.739 s | 2.936 s | 18 | 144 MB |
| thesisd | pdflatex | 2.676 s | 2.846 s | 10 | 107 MB |
| thesisd | pdflatex | 2.844 s | 3.353 s | 34 | 218 MB |
