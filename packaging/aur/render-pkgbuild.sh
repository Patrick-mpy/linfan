#!/usr/bin/env bash
#
# Renders the AUR package linfan-bin of a published release into <out-dir>: PKGBUILD (version and tarball checksum
# filled in) and linfan.install. .SRCINFO is not written here - it comes from `makepkg --printsrcinfo` on Arch, which
# the release pipeline runs after a test build.
# Needs: curl, jq (the checksum comes from the GitHub release, see ../release-checksums.sh).
#
#   packaging/aur/render-pkgbuild.sh <version> <out-dir>
#
set -euo pipefail

VERSION="${1:?usage: render-pkgbuild.sh <version> <out-dir>}"
OUT="${2:?usage: render-pkgbuild.sh <version> <out-dir>}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "ERROR: '$VERSION' is not a release version (X.Y.Z)." >&2; exit 1; }

SHA256=$(bash "$SCRIPT_DIR/../release-checksums.sh" "$VERSION" "linfan-$VERSION-linux-x64.tar.gz")

mkdir -p "$OUT"
sed -e "s/@VERSION@/$VERSION/g" -e "s/@SHA256@/$SHA256/g" "$SCRIPT_DIR/PKGBUILD" > "$OUT/PKGBUILD"
cp "$SCRIPT_DIR/linfan.install" "$OUT/linfan.install"
if grep -n '@[A-Z0-9]*@' "$OUT/PKGBUILD"; then
  echo "ERROR: unreplaced placeholders above." >&2
  exit 1
fi
echo "rendered linfan-bin $VERSION into $OUT"
