#!/usr/bin/env bash
#
# Submits the winget manifests of a published release: renders them (render-manifests.sh) and lets komac open the
# pull request on microsoft/winget-pkgs. Called by whichever pipeline publishes the Windows installer - only after the
# installer is uploaded, since its checksum comes from the release.
# Needs: curl, jq, tar, sha256sum, and in GITHUB_TOKEN a CLASSIC GitHub token with public_repo (komac cannot open the
# cross-repository pull request with a fine-grained one). Its account forks winget-pkgs; on its first pull request the
# Microsoft CLA bot asks that account to accept the CLA once, by a reply in the pull request.
#
#   packaging/winget/submit.sh <version>
#
set -euo pipefail

VERSION="${1:?usage: submit.sh <version>}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
[ -n "${GITHUB_TOKEN:-}" ] || { echo "ERROR: GITHUB_TOKEN (the winget token) is not set." >&2; exit 1; }

# Pinned: komac gets the token. The hash is GitHub's digest of the release asset; bump both together.
KOMAC_VERSION=2.17.2
KOMAC_SHA256=b03b020eec98acfb0b53e284a6e21815b884be33de6785b97e7a120f0e748966

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

bash "$SCRIPT_DIR/render-manifests.sh" "$VERSION" "$WORK/manifests"

curl -sSfL -o "$WORK/komac.tar.gz" \
  "https://github.com/russellbanks/Komac/releases/download/v$KOMAC_VERSION/komac-$KOMAC_VERSION-x86_64-unknown-linux-gnu.tar.gz"
echo "$KOMAC_SHA256  $WORK/komac.tar.gz" | sha256sum -c -
mkdir "$WORK/komac"
tar xzf "$WORK/komac.tar.gz" -C "$WORK/komac"
KOMAC="$(find "$WORK/komac" -type f -name komac | head -n1)"
[ -n "$KOMAC" ] || { echo "ERROR: no komac binary in the archive." >&2; exit 1; }
chmod +x "$KOMAC"

"$KOMAC" submit "$WORK/manifests" --yes
