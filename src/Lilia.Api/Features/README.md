# Features: the API's slices

The API is moving from layers (`Controllers/`, `Services/`) to feature slices, one slice per change
(2 Nov 2026; the plan and its order: `lilia-docs/reports/2026-11-02-api-vertical-slices.md`).

| Slice | State |
|---|---|
| `Library` | templates, snippets, formulas, tables, insertions: moved (step 2) |
| `References` | bibliography, references, citation styles: moved (step 2) |
| `Teams` | the first slice; its service moved in (step 2) |
| `Platform` | changelog, diagnostics, dev tools, e2e, logs, feedback, sync telemetry, coverage: moved (step 2) |
| `Steps` | a person's journey, step by step (30 Nov 2026): the request capture, the explicit steps (`Contracts/IUserSteps`), the writer, retention, `POST /api/me/steps/entry` |
| `EpubExport` | the EPUB v2 export (3 Dec 2026, piece 1): `GET /api/documents/{id}/export/epub`, catalog-driven, block by block, behind `Features:EpubExportV2` (off by default). Piece 2: EPUB 2.0.1, pictures from Lilia's LaTeX routes (maths fallback, TikZ, embeds), table notes/groups, sub-figures, the EPUBCheck/Ace gate (`?check=true`) and `epub_construct_findings` |
| `TypstApp` | Lilia for Typst, proof of concept 1 (12 Dec 2026): `api/typst/documents`, the hub `/hubs/typst`, a warm `typst watch` per open document in bubblewrap, behind `Features:TypstApp` (off by default; on for the test copy) |
| `Tools` | the public free tools (13 Dec 2026): `POST /api/tools/math-speech`, "Hear your formula" on liliaeditor.com (LaTeX → MathML and ClearSpeak words, on the EPUB's KaTeX and speech pools), no sign-in, limited per address |
| `Onboarding`, and the `Handlers/` of `Exports`, `Imports`, `Sharing`, `Telemetry`, `Versioning` | earlier; Accounts, Sharing, Connector come next (step 3) |

**Inside a slice:** `Controllers/`, `Services/`, and, for what other code may use, `Contracts/` (interfaces and
the records they take) or `Dtos/`. The namespace is the folder.

**Between slices:**
1. Code outside a slice uses it through its interfaces, `Contracts/` or `Dtos/`, never its services or
   controllers. `Program.cs` (the composition root) is the one exception: it registers them.
   `tests/Lilia.Api.Tests/Shared/SliceBoundaryTests.cs` fails on any other use, and runs on every API change.
2. What three or more slices need stays shared (plan limits, email, audit).
3. `Lilia.Engines` is the core: slices call it, it never calls them.

Tests sit in the same slice under `tests/Lilia.Api.Tests/Features/<Slice>/`.
