#!/usr/bin/env bash
# What people did today, from the API's activity file (14 Dec 2026, the owner: "strong tracing").
# Read-only. Prints the day's [Activity] lines, then a count per person.
#
#   ops/activity-today.sh                  # today, everyone
#   ops/activity-today.sh member-live-7a3  # today, the people whose id starts with this
#   DAY=20261213 ops/activity-today.sh     # another day (YYYYMMDD)
#   ACTIVITY_DIR=/some/dir ops/activity-today.sh   # another folder (default: production's)
#
# The file is written by the API (Features/Activity, Logging:ActivityPath): one line per connector call, API write and
# document opened, ids only, no content. Production's: ~/.local/share/lilia/logs/activity-YYYYMMDD.log, 90 days kept.
set -euo pipefail

dir="${ACTIVITY_DIR:-$HOME/.local/share/lilia/logs}"
day="${DAY:-$(date +%Y%m%d)}"
who="${1:-}"
file="$dir/activity-$day.log"

if [ ! -f "$file" ]; then
  echo "no activity file for $day ($file)"
  exit 0
fi

if [ -n "$who" ]; then
  lines=$(grep -F " user=$who" "$file" || true)
else
  lines=$(cat "$file")
fi

if [ -z "$lines" ]; then
  echo "no activity on $day${who:+ for $who*}"
  exit 0
fi

printf '%s\n' "$lines" | cut -c12-
echo
echo "== $day: actions per person (setup calls = initialize, tools/list…) =="
printf '%s\n' "$lines" | awk '
  {
    user = "-"; setup = 1
    for (i = 1; i <= NF; i++) {
      if ($i ~ /^user=/) user = substr($i, 6)
      if ($i ~ /^(result|status)=/) setup = 0
    }
    if (setup) s[user]++; else a[user]++
    seen[user] = 1
  }
  END {
    printf "%-40s %8s %8s\n", "user", "actions", "setup"
    for (u in seen) printf "%-40s %8d %8d\n", u, a[u], s[u]
  }' | { read -r header; echo "$header"; sort -k2,2nr; }
