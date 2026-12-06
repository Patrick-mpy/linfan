#!/usr/bin/env bash
#
# Builds  linfan_<version>_amd64.deb  from a self-contained linux-x64 publish (no .NET runtime
# required on the target). Needs: dotnet SDK + dpkg-deb (both present on the CI SDK image).
#
#   packaging/linux/build-deb.sh <version> [out-dir]
#
set -euo pipefail

VERSION="${1:?usage: build-deb.sh <version> [out-dir]}"
OUT="${2:-.}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
PKG="$STAGE/pkg"

bash "$REPO/packaging/publish-bin.sh" "$PKG/opt/linfan" "$VERSION"
# Debug symbols out - they keep the package slim.
find "$PKG/opt/linfan" -name '*.pdb' -delete

echo "==> assets (self-contained unit, GUI launcher, desktop entry, /usr/bin/linfan)"
install -m0755 "$SCRIPT_DIR/linfan-gui" "$PKG/opt/linfan/linfan-gui"
install -D -m0644 "$SCRIPT_DIR/linfan-daemon.service" "$PKG/lib/systemd/system/linfan-daemon.service"
install -D -m0644 "$REPO/packaging/linfan.desktop" "$PKG/usr/share/applications/linfan.desktop"
install -D -m0644 "$REPO/src/LinFan.App/Assets/linfan-icon.svg" \
  "$PKG/usr/share/icons/hicolor/scalable/apps/linfan.svg"
install -d "$PKG/usr/bin"
ln -sf /opt/linfan/linfan-gui "$PKG/usr/bin/linfan"

echo "==> DEBIAN control + maintainer scripts"
install -d "$PKG/DEBIAN"
sed "s/@VERSION@/$VERSION/" "$SCRIPT_DIR/debian/control" > "$PKG/DEBIAN/control"
for s in postinst prerm postrm; do
  install -m0755 "$SCRIPT_DIR/debian/$s" "$PKG/DEBIAN/$s"
done

echo "==> dpkg-deb build"
mkdir -p "$OUT"
DEB="$OUT/linfan_${VERSION}_amd64.deb"
# xz, not the zstd default of Ubuntu's dpkg (the CI image): the dpkg of Debian 10 and 11 cannot unpack zstd.
dpkg-deb -Zxz --root-owner-group --build "$PKG" "$DEB"
echo "built: $DEB"
