#!/usr/bin/env bash
#
# Publishes Daemon + App self-contained into ONE folder, so both run on one copy of the .NET runtime (two separate
# publishes carry it twice: linux-x64 ~157 MB instead of ~99 MB, win-x64 without PDBs ~182 MB instead of
# ~110 MB, and the two processes share no runtime pages). Used by linux/stage-tarball.sh (tarball, .run), linux/build-deb.sh and the
# Windows CI jobs (App\ of the ZIP and the installer). Needs: dotnet SDK.
#
#   packaging/publish-bin.sh <out-dir> [version] [rid]     # rid defaults to linux-x64
#
# Each app is published on its own first; a file both carry must be byte-identical, or the build stops - the second
# publish would otherwise silently replace an assembly the first one was built against.
#
set -euo pipefail

OUT="${1:?usage: publish-bin.sh <out-dir> [version] [rid]}"
VERSION="${2:-}"
RID="${3:-linux-x64}"
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

PUBLISH_ARGS=(-c Release -r "$RID" --self-contained)
if [ -n "$VERSION" ]; then
  PUBLISH_ARGS+=(-p:Version="$VERSION")
fi

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

echo "==> publish self-contained Daemon + App ($RID)"
dotnet publish "$REPO/src/LinFan.Daemon" "${PUBLISH_ARGS[@]}" -o "$WORK/daemon"
dotnet publish "$REPO/src/LinFan.App" "${PUBLISH_ARGS[@]}" -o "$WORK/app"

echo "==> merge into $OUT (shared files must match)"
conflicts=0
while IFS= read -r -d '' file; do
  rel="${file#"$WORK/app/"}"
  if [ -e "$WORK/daemon/$rel" ] && ! cmp -s "$file" "$WORK/daemon/$rel"; then
    echo "ERROR: Daemon and App ship different '$rel' - align the package versions." >&2
    conflicts=1
  fi
done < <(find "$WORK/app" -type f -print0)
[ "$conflicts" -eq 0 ] || exit 1

mkdir -p "$OUT"
cp -rT "$WORK/daemon" "$OUT"
cp -rT "$WORK/app" "$OUT"
