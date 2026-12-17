#!/bin/bash
# Download only at build time. The archive is cached, but each build extracts a clean,
# verified source tree. No GitHub, model server or desktop mod loader is needed on iOS.
set -euo pipefail
REV=7311dc83f8a7eeceb0937659e91b5c4ef0dbdb39
SHA=9d937e05f6421dd282d0aa7ac674015afb97b7aec51f870d8dab89a50dfa83cd
BASE="$(cd "$(dirname "$0")/.." && pwd)/build/ai"
if [[ "$BASE" == *" "* ]]; then BASE="$HOME/Library/Caches/sts2-ios-launch/ai"; fi
mkdir -p "$BASE"
ARCHIVE="$BASE/solver.tar.gz"
verify() { [[ -f "$1" && "$(shasum -a 256 "$1" | cut -d' ' -f1)" == "$SHA" ]]; }
if ! verify "$ARCHIVE"; then
    curl -fL --retry 3 "https://codeload.github.com/rank-Yu/sts2-solver/tar.gz/$REV" -o "$ARCHIVE.part"
    verify "$ARCHIVE.part" || { echo "Combat AI source checksum mismatch" >&2; exit 1; }
    mv "$ARCHIVE.part" "$ARCHIVE"
fi
TEMP="$(mktemp -d "$BASE/extract.XXXXXX")"
trap 'rm -rf "$TEMP"' EXIT
PREFIX="sts2-solver-$REV"
tar -xzf "$ARCHIVE" -C "$TEMP" --strip-components=1 \
    "$PREFIX/LICENSE" "$PREFIX/README.md" "$PREFIX/src/Core" "$PREFIX/src/Import" \
    "$PREFIX/src/Mod/Combat/NativeCardIdentity.cs" "$PREFIX/src/Mod/Combat/PlannedNativeSelector.cs" \
    "$PREFIX/tests/Golden/data/d1/k3-basic-potions/config.br"
test -f "$TEMP/src/Core/Sts2Solver.Core.csproj"
test -f "$TEMP/src/Import/Sts2Solver.Import.csproj"
rm -rf "$BASE/upstream"
mv "$TEMP" "$BASE/upstream"
echo "Spire Solver 0.2.29 ($REV)"
