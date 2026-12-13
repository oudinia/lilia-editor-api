#!/usr/bin/env python3
"""The API tests a branch's changes can affect (2 Nov 2026: "use a bit more intelligence for CI to
run only tests for which code has been modified").

    ops/affected-tests.py [base] [head]   base: what the branch is compared with (origin/main);
                                          head: a commit to look at instead of the working tree's

Prints a JSON object: {"mode": "all" | "some" | "fast" | "none", "filter": "...", "classes": n,
"why": [...], "admin": bool, "migrations": bool, "a11y": bool, "a11y_why": "..."} (a11y: the accessibility guard, A11Y). ops/ci-local.sh runs the tests it names; the
nightly run (ops/tex-tests.sh on the server) runs every test, so whatever this misses is found
within a day.

How a change reaches a test:
  1. the types the changed files declare;
  2. every source file that uses one of those types, and the types it declares, again and again
     (a change to something used everywhere so reaches everything, as it should);
  3. a test class that names one of the reached types, and a database test that calls the route of a
     reached controller (they reach the code through URLs, not type names).
Shared ground (Program.cs, the database context, project files, the test infrastructure, CI itself)
means every test, as does a selection of most of them.
"""
import json
import os
import re
import subprocess
import sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
TESTS = "tests/Lilia.Api.Tests/"

# A change here can affect any test: run them all.
EVERYTHING = [
    r"\.csproj$", r"\.slnx?$", r"Directory\.Build\.", r"\.props$", r"\.targets$", r"global\.json$",
    r"(^|/)nuget\.config$", r"^src/Lilia\.Api/Program\.cs$", r"appsettings[^/]*\.json$",
    r"^src/Lilia\.Infrastructure/Data/LiliaDbContext\.cs$",
    r"^tests/Lilia\.Api\.Tests/Integration/Infrastructure/", r"^tests/Lilia\.Api\.Tests/TestAssemblySetup\.cs$",
    r"^tests/Lilia\.Api\.Tests/Fixtures/", r"^ops/ci-local\.sh$", r"^ops/affected-tests\.py$",
]
# The admin console's code and tests: its tests run when they change (and every night).
ADMIN = [r"^src/Lilia\.Admin/", r"^tests/Lilia\.Admin\.Tests/"]
# What the database model is made of: the migrations check runs when one changes.
MODEL = [r"^src/Lilia\.Infrastructure/Migrations/", r"^src/Lilia\.Infrastructure/Data/",
         r"^src/Lilia\.Core/Entities/"]
# Nothing a test runs: documentation, the GitHub workflows (disabled), server scripts.
NOTHING = [r"\.md$", r"^docs/", r"^\.github/", r"^ops/", r"\.gitignore$", r"^LICENSE"]
# The accessibility guard (13 Dec 2026: the accessible PDF and EPUB must not regress silently; the nightly run is stopped,
# so it runs when the code it guards changes). A change here runs Category=A11yGuard (veraPDF PDF/UA-2 on a thesis and an
# ACM paper; EPUBCheck and Ace on the thesis' EPUB) as CI's "a11y" step, about 1 to 2 minutes; otherwise "skip a11y".
# The accessible PDF's code (tagging, formulas' alt text and words, document language), the EPUB export, and the
# compile templates the accessible PDF is made from (the LaTeX export, its preamble, tables' header rows, the publisher
# classes, Lilia's theme). CI_A11Y=1 runs it whatever changed, CI_A11Y=0 never; ops/a11y-check.sh runs it on demand.
A11Y = [
    r"(^|/)TaggedPdf[^/]*$", r"(^|/)TaggedMath[^/]*$", r"(^|/)MathSpeech[^/]*$", r"(^|/)SreMathSpeech[^/]*$",
    r"(^|/)DocumentLanguage[^/]*$", r"(^|/)Features/EpubExport/",
    r"^src/Lilia\.Api/Services/LaTeXExportService\.cs$", r"^src/Lilia\.Engines/LaTeXPreamble[^/]*\.cs$",
    r"^src/Lilia\.Engines/TableLayout\.cs$", r"^src/Lilia\.Engines/Publishers/", r"^src/Lilia\.Engines/Themes/[^/]*\.sty$",
    r"^tests/Lilia\.Api\.Tests/Features/Accessibility/", r"^ops/a11y-check\.sh$",
]


def a11y(changed):
    """Whether CI runs the accessibility guard, and why: the first changed path it guards, or the override."""
    forced = os.environ.get("CI_A11Y", "")
    if forced in ("0", "1"):
        return forced == "1", f"CI_A11Y={forced}"
    hit = next((c for c in changed if any_match(c, A11Y)), None)
    return (True, f"{hit} changed") if hit else (False, "no accessible-PDF or EPUB code changed")

# The chooser (29 Nov 2026, the owner: "3 min max" for an admin change, "add a layer to choose what to run each time").
#   CI_ONLY="AskLilia Billing"  run only the tests whose name holds one of these words, whatever changed
#   CI_LANE=full                shared ground and wide changes run every test, as before
#   CI_ALL=1                    everything (ops/ci-local.sh)
# By default CI is the dependency check alone (the owner, 29 Nov: "run through dependency checks, not full run
# anymore"): the tests that name what the change reaches, and the build. Shared ground (settings, project files,
# Program.cs, the DbContext) is followed like any other file: what no test names is checked by the build only.
# Nothing runs every test on a schedule any more (the nightly run was stopped the same day): CI_ALL=1 before a risky change.
ONLY = [w for w in os.environ.get("CI_ONLY", "").replace(",", " ").split() if re.fullmatch(r"[A-Za-z0-9_.]+", w)]
LANE = os.environ.get("CI_LANE", "auto")
# The model files every schema change touches, whoever owns the table.
MODEL_PLUMBING = [r"^src/Lilia\.Infrastructure/Migrations/", r"^src/Lilia\.Infrastructure/Data/LiliaDbContext\.cs$"]

DEPTH = int(os.environ.get("AFFECTED_DEPTH", "2"))
# The API's code: Lilia.Api, its contracts, and the slices that are projects (2 Nov 2026).
API_CODE = ("src/Lilia.Api/", "src/Lilia.Api.Contracts/", "src/Lilia.Features.")
COMPOSITION_ROOT = {"src/Lilia.Api/Program.cs", "src/Lilia.Admin/Program.cs", "src/Lilia.Tools.Api/Program.cs"}
DECL = re.compile(r"\b(?:class|record|struct|interface|enum)\s+([A-Z][A-Za-z0-9_]*)")
WORD = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
NAMESPACE = re.compile(r"^\s*namespace\s+([A-Za-z0-9_.]+)", re.M)
ROUTE = re.compile(r'\[Route\("([^"]*)"\)\]')
COMMENT = re.compile(r"//[^\n]*|/\*.*?\*/", re.S)


def git(*args):
    return subprocess.run(["git", "-C", ROOT, *args], capture_output=True, text=True, check=True).stdout


def any_match(path, patterns):
    return any(re.search(p, path) for p in patterns)


def sources(prefix):
    out = []
    for top, _, files in os.walk(os.path.join(ROOT, prefix)):
        if "/bin" in top or "/obj" in top:
            continue
        out += [os.path.relpath(os.path.join(top, f), ROOT) for f in files if f.endswith(".cs")]
    return out


def read(path):
    try:
        with open(os.path.join(ROOT, path), encoding="utf-8", errors="replace") as f:
            return f.read()
    except FileNotFoundError:
        return ""


def route_pattern(template, controller):
    """A controller's route as a pattern for the URLs tests write: a parameter is any segment."""
    template = template.strip("/~").replace("[controller]", controller)
    parts = []
    for seg in template.split("/"):
        parts.append(r'[^/"\s]+' if seg.startswith("{") else re.escape(seg))
    return re.compile("(?i)" + "/".join(parts) + r'(?=[/"?\s{]|$)')


# The URLs a test calls: "/api/…" in a string (plain or interpolated), up to a quote, a space or a query.
URL = re.compile(r'["`](/?api/[^"`\s?]*)')
OWNERS = []
CLASS_DECL = re.compile(r"\bclass\s+[A-Z]\w*Controller\b")
ACTION = re.compile(r'\[(?:Http(?:Get|Post|Put|Patch|Delete)|Route)(?:\("([^"]*)")?[^\]]*\]')


def _pattern(template, whole):
    parts = [r'[^/"\s]+' if seg.startswith("{") else re.escape(seg) for seg in template.strip("/").split("/") if seg]
    return re.compile("(?i)^/?" + "/".join(parts) + (r"/?$" if whole else r"(?=/|$)")), len(parts)


def owners():
    """Every controller's routes: its endpoints (base route + each action's) matched whole, and its base
    route as a prefix, each as (pattern, segment count, file, whole)."""
    if not OWNERS:
        for f in index()["src"]:
            if not f.startswith(API_CODE):
                continue
            text = COMMENT.sub("", read(f))
            decl = CLASS_DECL.search(text)
            if not decl:
                continue
            name = decl.group(0).split()[-1][: -len("Controller")].lower()
            head, body = text[: decl.start()], text[decl.end():]
            bases = [t.replace("[controller]", name).strip("~") for t in ROUTE.findall(head)] or [""]
            for base in bases:
                if base:
                    OWNERS.append((*_pattern(base, False), f, False))
                for action in ACTION.findall(body):
                    action = action.replace("[controller]", name)
                    template = action.lstrip("~") if action.startswith(("~", "/")) else f"{base}/{action}"
                    if template.strip("/"):
                        OWNERS.append((*_pattern(template, True), f, True))
    return OWNERS


def calls_reached_route(text, routes, reached_controllers):
    """Whether a test calls the route of a reached controller (3 Nov 2026). A URL belongs to the controller
    with an endpoint matching it whole, the most specific if several; else to the one whose base route is
    its longest prefix. /api/documents/{id}/comments is the comments controller's, not the documents
    controller's, though "api/documents" is a prefix of it (that prefix made every change near documents
    run Sharing's tests). A URL no controller claims keeps the old prefix rule, and so does a test whose
    URLs aren't plain strings."""
    urls = URL.findall(text)
    if not urls:
        return any(r.search(text) for r in routes)
    for url in urls:
        claims = [(n, f) for pattern, n, f, whole in owners() if whole and pattern.search(url)] \
            or [(n, f) for pattern, n, f, whole in owners() if not whole and pattern.search(url)]
        if claims:
            best = max(n for n, _ in claims)
            if any(f in reached_controllers for n, f in claims if n == best):
                return True
        elif any(r.search(url) for r in routes):
            return True
    return False


BASES = re.compile(r"\b(?:class|record|struct)\s+([A-Z]\w*)(?:<[^>{]*>)?(?:\([^){]*\))?\s*:\s*([^{;]+)")
INDEX = {}


def index():
    """Every source and test file: what it declares, the words it uses (comments aside), and what each
    declared type implements or extends."""
    if INDEX:
        return INDEX
    src_files, test_files = sources("src"), sources(TESTS)
    words, declares, bases = {}, {}, {}
    for f in src_files + test_files:
        text = COMMENT.sub("", read(f))
        words[f] = set(WORD.findall(text))
        declares[f] = set(DECL.findall(text))
        if f in src_files:
            for name, base_list in BASES.findall(text):
                bases.setdefault(name, set()).update(re.findall(r"\b([A-Z]\w*)", re.sub(r"\bwhere\b.*", "", base_list)))
    seen = {}
    for f in src_files:
        for d in declares[f]:
            seen[d] = seen.get(d, 0) + 1
    # The database context names every entity, and the model snapshot every table: through either, any
    # entity reached every file using the context (129) and so most tests (2 Nov 2026: one telemetry
    # table, used by 3 files, ran 4,231 tests). An entity is used through its table's DbSet instead:
    # db.Comments, not LiliaDbContext. A migration reaches the entities of the tables it touches.
    dbsets, tables, hubs = {}, {}, set()
    for f in src_files:
        text = read(f)
        # Entities and their mappings too: Document lists its Comments, so a change to Comment reached
        # Document and so everything; a navigation is a shape, not behaviour that changes with it.
        if (f.startswith(("src/Lilia.Infrastructure/Migrations/", "src/Lilia.Core/Entities/",
                          "src/Lilia.Infrastructure/Data/Configurations/"))
                or any(d.endswith("DbContext") for d in declares[f])):
            hubs.add(f)
        for entity, prop in re.findall(r"DbSet<(\w+)>\s+(\w+)", text):
            dbsets.setdefault(entity, set()).add(prop)
        m = re.search(r"IEntityTypeConfiguration<(\w+)>", text)
        t = re.search(r'ToTable\("(\w+)"', text)
        if m and t:
            tables[t.group(1)] = m.group(1)
    INDEX.update(src=src_files, tests=test_files, words=words, declares=declares, bases=bases, seen=seen,
                 dbsets=dbsets, tables=tables, hubs=hubs)
    return INDEX


def api_words():
    """Every identifier the API's own code uses (not the entities, not the admin)."""
    words = set()
    for prefix in API_CODE:
        for f in sources(prefix):
            words.update(WORD.findall(COMMENT.sub("", read(f))))
    return words


def admin_only(changed):
    """
    True when the change is the admin console's alone: its code and tests, plus (for a table of its own) the model
    plumbing and entity or configuration files whose types the API's code never names. Then the admin's tests and the
    migrations check are the whole of CI: no API test can tell the difference.
    """
    if not any(any_match(c, ADMIN) for c in changed):
        return False
    entities = []
    for c in changed:
        if any_match(c, ADMIN) or any_match(c, NOTHING) or any_match(c, MODEL_PLUMBING):
            continue
        if c.startswith(("src/Lilia.Core/Entities/", "src/Lilia.Infrastructure/Data/Configurations/")):
            entities.append(c)
            continue
        return False
    if not entities:
        return True
    used = api_words()
    for f in entities:
        for name in DECL.findall(read(f)):
            if name.removesuffix("Configuration") in used or name in used:
                return False
    return True


def select(changed):
    """What to run for these changed paths: {"mode", "why", "classes": [...], "admin", "migrations"}."""
    out = {"mode": "none", "why": "", "classes": [],
           "build": any(not any_match(c, NOTHING) for c in changed),
           "admin": any(any_match(c, ADMIN) for c in changed),
           "migrations": any(any_match(c, MODEL) for c in changed)}
    if not changed:
        return {**out, "why": "no change"}
    if ONLY:
        return {**out, "mode": "some", "classes": ONLY, "why": "CI_ONLY: " + " ".join(ONLY)}
    if LANE != "full" and admin_only(changed):
        return {**out, "why": "the admin console alone (its code, tests and own tables): the admin's tests and the migrations check"}
    if LANE == "full":
        for c in changed:
            if any_match(c, EVERYTHING):
                return {**out, "mode": "all", "why": f"{c} is shared ground"}
    code = [c for c in changed if not any_match(c, NOTHING) and not any_match(c, ADMIN)]
    if not code:
        return {**out, "why": "only documentation, scripts or the admin console changed"}

    ix = index()
    src_files, test_files, words, declares, bases, seen = (ix[k] for k in ("src", "tests", "words", "declares", "bases", "seen"))
    dbsets, tables, hubs = ix["dbsets"], ix["tables"], ix["hubs"]

    def named(types):
        # What code writes to use these types: their names, and an entity's DbSet property names.
        return set(types) | {p for t in types for p in dbsets.get(t, ())}

    def with_contracts(types):
        # A class reaches the interfaces and base classes it implements that Lilia declares: the
        # controllers use ICollaboratorService, not CollaboratorService (2 Nov: the implementation's
        # change reached no test).
        return types | {b for t in types for b in bases.get(t, ()) if seen.get(b, 0) == 1 or contract(b)}

    def contract(t):
        # An interface (IName) Lilia declares: followed even when another project declares the same
        # name (Lilia.Tools.Api has its own IEntitlementService), unlike a plain name such as Entry.
        return seen.get(t, 0) >= 1 and len(t) > 1 and t[0] == "I" and t[1].isupper()

    # 1. What changed: the types the changed .cs files declare; a resource (a .sty, a skill's .md,
    #    a template) by its file name, which the code that loads it spells out.
    reached = set()
    for c in code:
        if c.startswith("src/Lilia.Infrastructure/Migrations/"):
            # A migration (or its designer, or the snapshot): the entities of the tables it names.
            if not c.endswith((".Designer.cs", "ModelSnapshot.cs")):
                named_tables = set(re.findall(r'(?:table|name|principalTable):\s*"(\w+)"', read(c)))
                reached |= {tables[t] for t in named_tables if t in tables}
        elif c.startswith("src/") and c.endswith(".cs"):
            reached |= declares.get(c, set()) or {os.path.basename(c)[:-3]}
        elif c.startswith("src/"):
            name = os.path.basename(c)
            reached |= {next(iter(declares[f]), "") for f in src_files
                        if name in read(f) and declares[f]} - {""}
    reached = with_contracts(reached)
    # A Wolverine handler is called by no code: it runs when its event is published. So a changed
    # handler reaches the events it handles, and through them the code that publishes them, the
    # controllers above, and their tests (2 Nov: the share email's handler reached no test).
    events = {d for f in src_files if "/Events/" in f for d in declares[f]}
    for c in code:
        if c.endswith(".cs") and any(d.endswith("Handler") for d in declares.get(c, ())):
            reached |= words.get(c, set()) & events
    # 2. Through the code, DEPTH levels out: the direct users and their users. Further than that
    #    nearly every change reached the entities and the database context and so every test (a
    #    rendering change reached 353 of 382 classes); the nightly full run covers the rest. A name
    #    declared in more than one file (Entry, Result, Options) carries nothing past the change.
    frontier = set(reached)
    for _ in range(DEPTH):
        # Program.cs registers every service, so it "uses" everything: through it, any change reached
        # the 12 test classes built on Program (14% of test time). A change to Program.cs itself runs
        # everything (EVERYTHING above).
        users = {f for f in src_files if words[f] & named(frontier) and f not in COMPOSITION_ROOT and f not in hubs}
        new = with_contracts(set().union(*(declares[f] for f in users))) - reached if users else set()
        reached |= new
        frontier = {t for t in new if seen.get(t, 0) == 1 or contract(t)}

    # 3. The tests: changed test files, tests naming a reached type, database tests calling the route
    #    of a reached controller (in Controllers/ or a feature's folder).
    routes = []
    for f in src_files:
        if f.startswith(API_CODE) and declares[f] & reached and any(d.endswith("Controller") for d in declares[f]):
            name = next(d for d in declares[f] if d.endswith("Controller"))
            for t in ROUTE.findall(read(f)):
                routes.append(route_pattern(t, name[: -len("Controller")].lower()))
    reached_controllers = {f for f in src_files if f.startswith(API_CODE) and declares[f] & reached
                           and any(d.endswith("Controller") for d in declares[f])}
    classes = set()
    for f in test_files:
        if f in changed or words[f] & named(reached) or (routes and calls_reached_route(read(f), routes, reached_controllers)):
            text = read(f)
            ns = NAMESPACE.search(text)
            for cls in re.findall(r"^\s*public\s+(?:sealed\s+|partial\s+)*class\s+([A-Za-z0-9_]+)", text, re.M):
                classes.add(f"{ns.group(1)}.{cls}." if ns else f".{cls}.")
    all_classes = sum(len(re.findall(r"^\s*public\s+(?:sealed\s+|partial\s+)*class\s+\w+", read(f), re.M))
                      for f in test_files)
    if not classes:
        if LANE == "full":
            return {**out, "mode": "fast", "why": "code changed but no test names what it reaches: the fast lane"}
        return {**out, "why": "no test names what the change reaches: the build is the check"}
    # The slices' boundary test reads the source, not a type: it names nothing a change reaches.
    if any(c.startswith(API_CODE) for c in changed):
        classes.add("Lilia.Api.Tests.Shared.SliceBoundaryTests.")
    if LANE == "full" and len(classes) > 0.7 * all_classes:
        return {**out, "mode": "all", "why": f"{len(classes)} of {all_classes} test classes reached: all of them"}
    return {**out, "mode": "some", "classes": sorted(classes),
            "why": f"{len(reached)} types reached, {len(routes)} routes; {len(classes)} of {all_classes} test classes"}


def main():
    base = sys.argv[1] if len(sys.argv) > 1 else "origin/main"
    head = sys.argv[2] if len(sys.argv) > 2 else "HEAD"
    changed = [l for l in git("diff", "--name-only", f"{base}...{head}").splitlines() if l]
    if head == "HEAD":  # and what isn't committed yet
        changed += [l for l in git("diff", "--name-only", "HEAD").splitlines() if l and l not in changed]
    sel = select(changed)
    flt = "(" + "|".join(f"FullyQualifiedName~{c}" for c in sel["classes"]) + ")" if sel["classes"] else ""
    guard, guard_why = a11y(changed)
    print(json.dumps({"mode": sel["mode"], "filter": flt, "classes": len(sel["classes"]), "why": [sel["why"]],
                      "changed": len(changed), "admin": sel["admin"], "migrations": sel["migrations"],
                      "build": sel.get("build", True), "a11y": guard, "a11y_why": guard_why}))


if __name__ == "__main__":
    try:
        main()
    except SystemExit:
        raise
    except Exception as e:  # never fewer tests because the selector broke
        print(json.dumps({"mode": "all", "filter": "", "classes": 0, "why": [f"the selector failed: {e}"],
                          "changed": 0, "admin": True, "migrations": True, "a11y": True, "a11y_why": "the selector failed"}))
