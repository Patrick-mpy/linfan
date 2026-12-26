#!/usr/bin/env bash
#
# Renders the winget manifests of a published release into <out-dir>, ready for `komac submit` or `winget validate`.
# The three YAML files next to this script are the templates and the only place the package metadata lives: the
# release pipeline renders them for every version (instead of `komac update`, which rebuilds the installer entries
# from its own analysis and would drop the silent switches below).
# Needs: curl, jq (the installer checksum comes from the GitHub release, see ../release-checksums.sh).
#
#   packaging/winget/render-manifests.sh <version> <out-dir>
#
# Why the installer manifest looks the way it does:
#   - /NORESTART: a first install adds the user to "LinFan Users" and asks for a restart (NeedRestart in linfan.iss) -
#     a silent install must never restart the machine. /RESTARTEXITCODE=3010 reports that need to winget instead.
#   - Exit 7: the running service could not be stopped (PrepareToInstall). Exit 10: the files are installed, but
#     setting up the service failed (GetCustomSetupExitCode).
#   - ProductCode LinFan_is1: Inno derives it from AppName, since linfan.iss sets no AppId. Never switch it to a GUID -
#     existing installations would keep a second entry in "Installed apps".
#   - PawnIO: the Windows backend needs it to read and write the mainboard chips; the setup does not bundle it.
#
set -euo pipefail

VERSION="${1:?usage: render-manifests.sh <version> <out-dir>}"
OUT="${2:?usage: render-manifests.sh <version> <out-dir>}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "ERROR: '$VERSION' is not a release version (X.Y.Z)." >&2; exit 1; }

SHA256=$(bash "$SCRIPT_DIR/../release-checksums.sh" "$VERSION" "LinFan-Setup-$VERSION-win-x64.exe")

mkdir -p "$OUT"
for template in "$SCRIPT_DIR"/LinFan.LinFan*.yaml; do
  # winget-pkgs expects the hash in upper case.
  sed -e "s/@VERSION@/$VERSION/g" -e "s/@SHA256@/${SHA256^^}/g" "$template" > "$OUT/$(basename "$template")"
done
if grep -n '@[A-Z0-9]*@' "$OUT"/*.yaml; then
  echo "ERROR: unreplaced placeholders above." >&2
  exit 1
fi
echo "rendered winget manifests for $VERSION into $OUT"
