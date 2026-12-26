#!/usr/bin/env bash
#
# SHA-256 checksums of a published GitHub release, as GitHub computed them from the uploaded bytes - so they always
# match what users download, even for files that were signed after the build.
#   - With an asset name: prints that asset's hash (the winget and AUR manifests take it from here).
#   - Without one: prints SHA256SUMS.txt for every asset but SHA256SUMS.txt itself ("<hash>  <name>" lines). Two
#     pipelines upload assets to the same release - the main pipeline and, once Windows is signed, the GitHub workflow -
#     so each rebuilds the list from the release itself instead of merging into a copy of its own.
# Needs: curl, jq. GITHUB_REPO (owner/name) defaults to the public repository; GITHUB_TOKEN, when set, only lifts the
# API rate limit - the release is public.
#
#   packaging/release-checksums.sh <version> [<asset-name>]
#
set -euo pipefail

VERSION="${1:?usage: release-checksums.sh <version> [<asset-name>]}"
ASSET="${2:-}"
REPO="${GITHUB_REPO:-Patrick-mpy/linfan}"

auth=()
[ -z "${GITHUB_TOKEN:-}" ] || auth=(-H "Authorization: token $GITHUB_TOKEN")

# "<hash>  <name>" for every asset; an asset without a SHA-256 digest yields a line the check below rejects.
lines=$(curl -sSfL "${auth[@]}" -H "Accept: application/vnd.github+json" \
  "https://api.github.com/repos/$REPO/releases/tags/v$VERSION" \
  | jq -r '.assets[] | select(.name != "SHA256SUMS.txt") | "\((.digest // "") | ltrimstr("sha256:"))  \(.name)"')

if [ -n "$ASSET" ]; then
  line=$(awk -v n="$ASSET" '{ name = $0; sub(/^[^ ]*  /, "", name) } name == n' <<<"$lines")
  [[ "$line" =~ ^([0-9a-f]{64})\ \  ]] || {
    echo "ERROR: release v$VERSION has no asset '$ASSET' with a SHA-256 digest." >&2
    exit 1
  }
  echo "${BASH_REMATCH[1]}"
  exit 0
fi

[ -n "$lines" ] || { echo "ERROR: release v$VERSION has no assets." >&2; exit 1; }
if grep -Ev '^[0-9a-f]{64}  ' <<<"$lines" >&2; then
  echo "ERROR: the assets above have no SHA-256 digest." >&2
  exit 1
fi
echo "$lines"
