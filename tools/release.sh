#!/usr/bin/env bash
# Prepares release X.Y.Z on a branch of its own for the owner to push; run it from a clean checkout of main in Git Bash:
#   tools/release.sh 0.12.0
# It turns CHANGELOG.md's Unreleased section into "## X.Y.Z" (under a new, empty Unreleased), sets the version in
# src/UnifiMcp/UnifiMcp.csproj (its one source), deploy/compose.yaml's image tag, server.json, the Dockerfile's label and
# each plugin's plugin.json for Claude Code and for Codex (so `claude plugin update` sees the release),
# regenerates deploy/SHA256SUMS with the command in CONTRIBUTING.md, and commits it all as "chore: vX.Y.Z" on the branch
# release/vX.Y.Z. It pushes, tags and publishes nothing: the owner pushes the branch, merges its pull request, then
# tags the merge commit vX.Y.Z, which starts the image, release and registry jobs (.github/workflows/image.yml).
# A patch release needs only fixes under Unreleased; an empty Unreleased section is refused.
set -euo pipefail

version=${1:-}
if ! [[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
  echo "usage: tools/release.sh X.Y.Z (got '${version}', which is not a version)" >&2
  exit 2
fi

cd "$(git rev-parse --show-toplevel)"
status=$(git status --porcelain)
if [ -n "$status" ]; then
  echo "The working tree has changes; commit or set them aside first:" >&2
  printf '%s\n' "$status" >&2
  exit 1
fi

if grep -qx "## ${version//./\.}" CHANGELOG.md; then
  echo "CHANGELOG.md already has a ## $version section: $version is released." >&2
  exit 1
fi
unreleased=$(awk '/^## / { if (on) exit; if ($0 == "## Unreleased") { on = 1; next } } on' CHANGELOG.md)
if ! grep -q '^- ' <<< "$unreleased"; then
  echo "CHANGELOG.md's Unreleased section has no entries: there is nothing to release." >&2
  exit 1
fi

# The branch first, so a leftover one stops the script before any file changes, and the edits land on the new branch.
branch="release/v${version}"
if git show-ref --verify --quiet "refs/heads/${branch}"; then
  echo "The branch ${branch} already exists (an earlier preparation?). Delete it or release another version." >&2
  exit 1
fi
from=$(git rev-parse --abbrev-ref HEAD)
git switch -q -c "$branch"
# A step below that fails leaves half-made edits on the new branch, and the next run would refuse it: say how to undo.
trap 'echo "Stopped partway on ${branch}. To start again: git reset -q --hard && git switch -q ${from} && git branch -D ${branch}" >&2' ERR

# CHANGELOG: the Unreleased entries become this version's section, under a new, empty Unreleased.
awk -v v="$version" '!done && $0 == "## Unreleased" { print; print ""; print "## " v; done = 1; next } { print }' CHANGELOG.md > CHANGELOG.md.new
mv CHANGELOG.md.new CHANGELOG.md

sed -i "s|<Version>[^<]*</Version>|<Version>${version}</Version>|" src/UnifiMcp/UnifiMcp.csproj
sed -i "s|^\(\s*image: unifi-mcp:\).*$|\1${version}|" deploy/compose.yaml
sed -i -e "s|^\(  \"version\": \)\"[^\"]*\"|\1\"${version}\"|" \
       -e "s|\(\"identifier\": \"ghcr.io/graf3x/unifi-mcp:\)[^\"]*\"|\1${version}\"|" server.json
sed -i "s|^LABEL org.opencontainers.image.version=\"[^\"]*\"|LABEL org.opencontainers.image.version=\"${version}\"|" Dockerfile
plugins=(plugins/*/.claude-plugin/plugin.json plugins/*/.codex-plugin/plugin.json)
sed -i "s|^\(  \"version\": \)\"[^\"]*\"|\1\"${version}\"|" "${plugins[@]}"

# The Fleet build checks these sums (deploy/Dockerfile); the csproj just changed, so they change too.
sha256sum -b $(git ls-files src/UnifiMcp openapi/network | LC_ALL=C sort) > deploy/SHA256SUMS

git add CHANGELOG.md src/UnifiMcp/UnifiMcp.csproj deploy/compose.yaml server.json Dockerfile deploy/SHA256SUMS "${plugins[@]}"
git commit -q -m "chore: v${version}"

echo "Committed \"chore: v${version}\" on ${branch}. Next, by hand:"
echo "  1. Review it: git show"
echo "  2. Push the branch and open its pull request into main."
echo "  3. Once it is merged, tag the merge commit v${version} on main and push the tag."
