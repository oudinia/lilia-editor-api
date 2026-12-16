# TeX IR: title-block proof of concept (launch-bot #318)

Research only, 8 Dec 2026. Nothing in the API references this project, so it never ships with production. Its
tests are `Batch318TexIrTitleBlockTests` in `tests/Lilia.Api.Tests/Research/TexIr/`. The corpus results are in
[REPORT.md](REPORT.md).

## What it does

It reads a `.tex` file into **raw spans plus title-block elements**: `\title[short]{…}`, `\author` (with `\and`,
`\thanks`, `\\` and affiliation lines), `\date`, `\maketitle` and beamer's `\titlepage`. Their neighbours (`\affiliation`,
`\address`, `\email`, `\institute`, `\subtitle`, `\preprint`…) are read the same way; `\address`, `\curraddr` and
`\urladdr` only in the AMS classes, REVTeX and elsarticle, where they are an affiliation (in letter, `\address` is the
sender's address and stays raw). `\titlepage` outside beamer opens the titlepage environment and stays raw. Everything else stays raw TeX.

| Brief | How |
|---|---|
| Lossless, byte for byte | Every character sits in exactly one leaf of a concrete syntax tree, so the leaves joined in order give the source back. BOM and CRLF are kept. A file that isn't UTF-8 is kept whole as bytes, and its encoding is never guessed. |
| Zip package like OOXML | `[Content_Types].xml`, `_rels/.rels`, `tex/document.xml` (raw spans and references, in order), `tex/_rels/document.xml.rels`, `tex/title.xml` (each element's tree). The package is deterministic. Text XML can't hold (form feed, NUL) is stored as base64. Reading checks the package against its own text and refuses one that contradicts it. |
| Edits change only title lines | `SetTitle` replaces the argument, or adds a `\title` line before `\begin{document}` (after it for REVTeX). `AddAuthor` uses `\and` in a shared `\author`; amsart, REVTeX and elsarticle get their own `\author` line plus `\address`/`\affiliation`. Every edit reads its result back and is refused unless the reader sees exactly the intended change, placed before `\maketitle`. |
| Never guess: keep raw, refuse with a clear message | Each of these produces a *finding* that refuses edits of the commands it affects: `\catcode` and `\ExplSyntaxOn` (the rest of the file stays raw); `\def\@title` and the other internals; redefining `\title`, `\author`, `\date`, `\and` or `\thanks`; a custom `\maketitle` that doesn't print `\@title`; a title command inside a macro definition (user macros), inside a TeX conditional, or built with `\csname`/`\expandafter`; an argument that isn't a braced group; `\title` set twice; a missing title when the file `\input`s other files. A file where nothing prints the title block (no `\maketitle` or beamer `\titlepage`, and not a class known to print it: elsarticle's `frontmatter`, moderncv's `\makecvtitle`) refuses both edits, since they would change nothing on the page and adding `\maketitle` would change its layout. `\providecommand` of `\title`, `\author`, `\date`, `\thanks` or `\and` changes nothing (LaTeX defines them first), so it is noted, not blocking. Comments, `\verb` and verbatim environments are never read as commands, and nothing after `\end{document}` is. |
| New values are safe | A new value is refused if its braces are unbalanced, it has an unescaped `%`, it has an empty line, or it contains a definition, catcode or `\begin`/`\end{document}`. |

## Results (corpus of 16 files)

- **16 of 16** files round-trip exactly, both as text and through the package. The same holds for 2,400 seeded random
  edits of them, and for random bytes.
- **0** edits touched a line outside the title block. Set title: 10 done, 6 refused with their reasons. Add author:
  11 done, 5 refused.
- Every edited file still compiles with pdflatex (TeX Live 2026), and the new title and author show in the PDF.
  Checked by hand on 9 files on 8 Dec; this is not an automated test.
- Read, package, read back and write: about **0.35 ms per file** (median).

## Real files (8 Dec 2026)

The reader as is, over 661 real `.tex` files: Lilia's 178 import fixtures and the 21 lilia-docs demos, and the 462 files in
lilia-launch-bot's `outbox/` (264 of Lilia's own exports, 51 reduced user repros, 147 other user sources). All 661
round-trip exactly, as text and through the package. Running it found three things, fixed here: `\providecommand{\thanks}`
in every Lilia export was read as a redefinition and blocked add-author; edits were "done" in files where nothing prints the
title; and a `\begin{document}` on the first line, or sharing its line, put the new line in the wrong place.

## Limits (on purpose, for a first PoC)

- It reads **syntax, not meaning**. It doesn't run TeX, so it refuses whatever only running TeX would settle
  (conditionals, user macros that set the title).
- Arguments stay TeX text: `Jane Doe\inst{1}` is a name as written.
- Beamer's short author form (`\author[J.~Doe \and A.~Roe]{…}`) isn't updated when a person is added.
- `[short]` is read as an optional argument for every class. In `article`, `\title[x]{y}` is an error anyway.

## Next (from the brief)

Sections, then user macros (recording their expansion, not guessing it), then the engine side through LuaTeX
callbacks, measuring fidelity and speed on Lilia's real corpus (the TeX Stack Exchange questions, import tests,
known import failures).

## Run it

```bash
dotnet run --project src/Lilia.Research.TexIr -- report src/Lilia.Research.TexIr/corpus src/Lilia.Research.TexIr/REPORT.md
dotnet run --project src/Lilia.Research.TexIr -- pack paper.tex paper.texir
dotnet run --project src/Lilia.Research.TexIr -- set-title paper.tex 'New Title' out.tex
dotnet run --project src/Lilia.Research.TexIr -- add-author paper.tex 'Ada Lovelace' 'Analytical Engine Society' out.tex
dotnet test tests/Lilia.Api.Tests --filter "FullyQualifiedName~Batch318"
```
