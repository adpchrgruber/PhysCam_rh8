#!/bin/zsh
# Builds the Rhino 8 Package Manager (Yak) package for PhysCam.
#
#   packaging/build-yak.sh
#
# Output: dist/physcam-<version>-rh8_0-any.yak  (net7.0 + net48 builds in one package, Mac and Windows)
# Install locally: drag the .yak onto a Rhino 8 window, or see README "Install".
set -euo pipefail

ROOT="${0:A:h:h}"
YAK="${YAK:-/Applications/Rhino 8.app/Contents/Resources/bin/yak}"
[[ -x "$YAK" ]] || YAK="$(command -v yak || true)"
[[ -n "$YAK" && -x "$YAK" ]] || { echo "yak not found (set YAK=/path/to/yak)"; exit 1; }

VERSION="$(sed -n 's/^version: *//p' "$ROOT/packaging/manifest.yml")"
CSPROJ_VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/src/PhysCam/PhysCam.csproj")"
if [[ "$VERSION" != "$CSPROJ_VERSION" ]]; then
  echo "Version mismatch: manifest.yml has $VERSION, PhysCam.csproj has $CSPROJ_VERSION"; exit 1
fi

echo "== build $VERSION"
dotnet build "$ROOT/src/PhysCam/PhysCam.csproj" -c Release -nologo -v q

echo "== tests"
dotnet run --project "$ROOT/tests/PhysCam.Tests" -v q | tail -1

STAGE="$ROOT/dist/stage"
rm -rf "$STAGE"
mkdir -p "$STAGE/net7.0" "$STAGE/net48"
cp "$ROOT/src/PhysCam/bin/Release/net7.0/PhysCam.rhp" "$STAGE/net7.0/"
cp "$ROOT/src/PhysCam/bin/Release/net48/PhysCam.rhp" "$STAGE/net48/"
cp "$ROOT/packaging/manifest.yml" "$ROOT/packaging/icon.png" "$STAGE/"
cp "$ROOT/README.md" "$STAGE/README.md"

echo "== yak build"
( cd "$STAGE" && "$YAK" build --platform any )
mv -f "$STAGE"/*.yak "$ROOT/dist/"
rm -rf "$STAGE"
ls -l "$ROOT/dist/"*.yak
