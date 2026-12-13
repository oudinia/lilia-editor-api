#!/usr/bin/env bash
# The accessibility guard, on demand (13 Dec 2026). Lilia sells an accessible PDF (PDF/UA-2, MathML, spoken formulas)
# and an accessible EPUB (EPUBCheck, Ace, the conformance claim); the 12 Dec audit found nothing automatic protected
# either. This runs the tests in Category=A11yGuard:
#   AccessiblePdfGuardTests   a thesis (chapters, abstract, a table with a header row, a TikZ figure with alt text, a
#                             footnote, ten formulas, an Arabic and a Persian line) and an ACM sigconf paper, compiled as
#                             the accessible export does, checked by veraPDF (Docker verapdf/cli:v1.30.3, -f ua2): 0
#                             failed rules; every Formula has /Alt; TH header cells; no figures/tables end groups; no
#                             U+FE02/FE03 in a ToUnicode map
#   AccessibleEpubGuardTests  the thesis as EPUB 3.4 through the export's gate (EPUBCheck 5.4.0, Ace): 0 errors; one
#                             alttext per formula, in words; the conformance claim written and still valid
# ops/ci-local.sh runs it when a branch touches what it guards (ops/affected-tests.py, A11Y); this runs it any time.
#
#   ops/a11y-check.sh            build the tests, then run the guard (under the machine's heavy-step lock)
#   ops/a11y-check.sh --no-build the tests are built already
#   ops/a11y-check.sh --in-ci    from ops/ci-local.sh: built, and the caller holds the lock and the memory cap
#
# Prints a summary line per check and the verdict, A11Y CHECK: PASS or FAIL; exits non-zero on FAIL.
# Needs Docker (and the veraPDF image), LuaLaTeX, Node with Speech Rule Engine, Java with EPUBCheck, Ace, and the test
# Postgres (the EPUB catalog). A missing tool fails its test by name. Files and reports: $TMPDIR/lilia-a11y-guard/.
set -u
cd "$(dirname "$0")/.."
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$HOME/.local/bin:$PATH"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
# No MSBuild workers left behind (15 Nov 2026: orphaned workers and a full run got the desktop app killed; no swap).
export MSBUILDDISABLENODEREUSE=1
[ -f "$HOME/.config/lilia/test-pg.env" ] && { set -a; . "$HOME/.config/lilia/test-pg.env"; set +a; }

BUILD=1 IN_CI=0
for arg in "$@"; do
  case "$arg" in
    --no-build) BUILD=0 ;;
    --in-ci) BUILD=0; IN_CI=1 ;;
    -h|--help) sed -n '2,24p' "$0"; exit 0 ;;
    *) echo "unknown option: $arg (see --help)"; exit 2 ;;
  esac
done

# One heavy step at a time on this machine (4 Dec 2026: three builds at once nearly exhausted its memory).
LOCK=/tmp/claude-1001/heavy2.lock
if [ "$IN_CI" = 0 ] && [ -z "${A11Y_LOCKED:-}" ] && [ -d "$(dirname "$LOCK")" ]; then
  echo "waiting for the heavy-step lock ($LOCK)…"
  A11Y_LOCKED=1 exec flock -o "$LOCK" "$0" "$@"
fi

LOG_DIR=${CI_LOG_DIR:-/tmp/claude-1001/ci-local}
mkdir -p "$LOG_DIR"
LOG="$LOG_DIR/a11y-$(git rev-parse --abbrev-ref HEAD | tr '/' '-').log"
OUT="${TMPDIR:-/tmp}/lilia-a11y-guard"
mkdir -p "$OUT"; rm -f "$OUT/summary.txt"
START=$SECONDS

if [ "$BUILD" = 1 ]; then
  if ! timeout 900 dotnet build -v q tests/Lilia.Api.Tests >"$LOG" 2>&1; then
    echo "FAIL build ($LOG)"; grep -E "error [A-Z]+[0-9]+" "$LOG" | sort -u | head -10 | sed 's/^/     /'
    echo "A11Y CHECK: FAIL ($((SECONDS - START))s)"; exit 1
  fi
fi

# Run alone, the suite gets the same 9 GB cap as `lilia ci` (inside CI the caller's cap holds).
CMD=(dotnet test tests/Lilia.Api.Tests --no-build --filter "Category=A11yGuard" --blame-hang-timeout 5m
     --logger "console;verbosity=minimal")
if [ "$IN_CI" = 0 ] && command -v systemd-run >/dev/null; then
  CMD=(systemd-run --user --scope --quiet -p MemoryMax=9G -p MemorySwapMax=0 -- "${CMD[@]}")
fi
timeout 900 "${CMD[@]}" >>"$LOG" 2>&1

[ -f "$OUT/summary.txt" ] && sed 's/^/  /' "$OUT/summary.txt"
summary=$(grep -E "^(Passed|Failed)! " "$LOG" | tail -1)
if ! grep -qE "Test Run Aborted|test run was aborted" "$LOG" && [[ "$summary" == Passed!*"Failed:     0,"* ]] \
   && [[ "$summary" =~ Passed:\ +([0-9]+) ]] && [ "${BASH_REMATCH[1]}" -ge 2 ]; then
  echo "A11Y CHECK: PASS ($((SECONDS - START))s)  ${summary#*- }"
  exit 0
fi
# What failed, in a few lines: the test, then the assertion's first lines.
grep -E "^\s+Failed [A-Za-z]" "$LOG" | sed 's/^\s*/  /' | head -5
grep -E -A4 "^\s+Error Message:" "$LOG" | grep -vE "^\s+Error Message:|^--$" | sed 's/^\s*/     /' | head -16
echo "A11Y CHECK: FAIL ($((SECONDS - START))s)  ${summary:-no summary (a hang, a crash, or no test ran)}  ($LOG)"
exit 1
