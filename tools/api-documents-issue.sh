#!/usr/bin/env bash
# Keeps the one api-documents issue current from a drift run's output folder (tools/ApiDocuments drift --out <dir>).
# The daily workflow (.github/workflows/api-documents.yml) runs it in the only job that holds issues: write; it reads no
# upstream source itself, and the body and comment it posts are the tool's, built only from checked values.
#
#   tools/api-documents-issue.sh <drift output folder>     needs gh, with GH_TOKEN and GH_REPO set
#
# - No issue yet: opens one when there are findings, labelled api-documents (and security when one is a security
#   finding), and does nothing when there are none.
# - An issue: its body is replaced every run; the security label follows the findings. When the set of findings changed
#   (the fingerprint on the body's last line), it comments, closes the issue when nothing is left and reopens it when
#   findings come back. An issue the owner closed stays closed while the findings stay the same.
# It never opens a pull request: intake is always the owner's own.
set -euo pipefail

dir=${1:?usage: tools/api-documents-issue.sh <drift output folder>}
label=api-documents
title="API documents: the mirror or the official list moved"

fingerprint=$(tr -d '[:space:]' < "$dir/fingerprint")
count=$(tr -d '[:space:]' < "$dir/count")
security=$(tr -d '[:space:]' < "$dir/security")
# The output is the tool's own, but nothing that does not look like it reaches gh.
[[ $fingerprint =~ ^([0-9a-f]{16}|none)$ ]] || { echo "issue: bad fingerprint" >&2; exit 2; }
[[ $count =~ ^[0-9]+$ ]] || { echo "issue: bad count" >&2; exit 2; }
[[ $security =~ ^(true|false)$ ]] || { echo "issue: bad security flag" >&2; exit 2; }
for f in body.md comment.md; do [ -s "$dir/$f" ] || { echo "issue: $f is missing" >&2; exit 2; }; done

# Labels the first run needs; an existing one is left as the owner set it.
gh label create "$label" --color 0e8a16 --description "The daily API document drift check" >/dev/null 2>&1 || true
if [ "$security" = true ]; then
  gh label create security --color b60205 --description "Needs a look for security reasons" >/dev/null 2>&1 || true
fi

number=$(gh issue list --label "$label" --state all --limit 1 --json number --jq '.[0].number // empty')
if [ -z "$number" ]; then
  if [ "$count" -eq 0 ]; then echo "issue: no drift and no issue; nothing to do"; exit 0; fi
  labels=(--label "$label")
  if [ "$security" = true ]; then labels+=(--label security); fi
  gh issue create --title "$title" --body-file "$dir/body.md" "${labels[@]}"
  exit 0
fi
[[ $number =~ ^[0-9]+$ ]] || { echo "issue: gh gave no issue number" >&2; exit 1; }

state=$(gh issue view "$number" --json state --jq .state)
previous=$(gh issue view "$number" --json body --jq .body | sed -n 's/^Findings: `\([0-9a-fnoe]*\)`$/\1/p' | tail -n 1)

if [ "$security" = true ]; then
  gh issue edit "$number" --add-label security
else
  gh issue edit "$number" --remove-label security >/dev/null 2>&1 || true
fi

if [ "$fingerprint" = "$previous" ]; then
  gh issue edit "$number" --body-file "$dir/body.md"
  echo "issue: #$number is current; the findings did not change"
  exit 0
fi
# The body carries the fingerprint, so it is written last: if the comment or the state change fails, the next run
# still sees the old fingerprint and tries again.
gh issue comment "$number" --body-file "$dir/comment.md"
if [ "$count" -eq 0 ] && [ "$state" = OPEN ]; then
  gh issue close "$number"
elif [ "$count" -gt 0 ] && [ "$state" = CLOSED ]; then
  gh issue reopen "$number"
fi
gh issue edit "$number" --body-file "$dir/body.md"
echo "issue: #$number updated; the findings changed ($previous -> $fingerprint)"
