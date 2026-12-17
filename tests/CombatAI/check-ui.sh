#!/bin/bash
# Exercise the real touch translator and game font in an isolated headless Godot project.
set -euo pipefail
cd "$(dirname "$0")/../.."
BUILD="$PWD/build"
if [[ "$BUILD" == *" "* ]]; then BUILD="$HOME/Library/Caches/sts2-ios-launch"; fi
[[ -f "$BUILD/work/sts2.pck" ]] || { echo "Build the game first" >&2; exit 1; }
export DOTNET_ROOT="$BUILD/tools/dotnet" PATH="$BUILD/tools/dotnet:$PATH"
TEMP="$(mktemp -d "$BUILD/test-ui.XXXXXX")"
trap 'rm -rf "$TEMP"' EXIT
mkdir -p "$TEMP/port"
cp src/pck/port/{combat_ai,touch_input}.gd "$TEMP/port/"
cp tests/CombatAI/overlay.gd "$TEMP/"
cat > "$TEMP/project.godot" <<'GODOT'
config_version=5
[display]
window/size/viewport_width=1680
window/size/viewport_height=960
window/stretch/mode="canvas_items"
window/stretch/aspect="expand"
[input_devices]
pointing/emulate_mouse_from_touch=false
GODOT
"$BUILD/tools/godot/Godot_mono.app/Contents/MacOS/Godot" --headless --path "$TEMP" --script overlay.gd
