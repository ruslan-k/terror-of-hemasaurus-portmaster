#!/usr/bin/env bash
# Build and assemble a native ARM64 PortMaster package for Terror of Hemasaurus
# (Steam build, MonoGame 3.8 DesktopGL -> Native OpenGL ES 3.0 + Mono 6.12 ARM64).
#
# Usage:
#   ./build.sh --game <path-to-Terror-of-Hemasaurus-Steam-dir>
#              [--out <dir>] [--aot-dir <dir-with-arm64-aot-so>] [--rebuild-launcher]
set -euo pipefail

ROOT="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
GAME_SRC=""
OUT_DIR="$ROOT/out/portmaster"
AOT_DIR=""
REBUILD_LAUNCHER=0

while [ $# -gt 0 ]; do
  case "$1" in
    --game)             GAME_SRC="$2"; shift 2 ;;
    --out)              OUT_DIR="$2"; shift 2 ;;
    --aot-dir)          AOT_DIR="$2"; shift 2 ;;
    --rebuild-launcher) REBUILD_LAUNCHER=1; shift ;;
    -h|--help)          sed -n '2,8p' "$0"; exit 0 ;;
    *)                  echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

if [ -z "$GAME_SRC" ] || [ ! -d "$GAME_SRC" ]; then
  echo "Error: specify --game <path-to-Terror-of-Hemasaurus-Steam-dir>." >&2
  exit 2
fi
GAME_SRC="$(cd -P "$GAME_SRC" && pwd -P)"

for req in TerrorOfHemasaurus.exe MonoGame.Framework.dll KFFramework.dll "FarseerPhysics MonoGame.dll" Content; do
  if [ ! -e "$GAME_SRC/$req" ]; then
    echo "Error: missing '$req' in $GAME_SRC" >&2
    exit 1
  fi
done

DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
if [ ! -x "$DOTNET" ]; then
  echo "Error: .NET 8 SDK ('dotnet') is required." >&2
  exit 1
fi
if [ -z "${DOTNET_ROOT:-}" ]; then
  export DOTNET_ROOT="$(dirname "$(readlink -f "$DOTNET")")"
fi

# 1. Optionally cross-compile toh_mono (ARM64 ELF, GLIBC_2.17)
if [ "$REBUILD_LAUNCHER" -eq 1 ] || [ ! -x "$ROOT/port/terrorofhemasaurus/toh_mono" ]; then
  if command -v zig >/dev/null 2>&1; then
    echo "[1/4] Cross-compiling toh_mono via zig cc (aarch64-linux-gnu.2.17)..."
    zig cc -target aarch64-linux-gnu.2.17 -O2 -s \
      "$ROOT/tools/toh_mono/toh_mono.c" -ldl \
      -o "$ROOT/port/terrorofhemasaurus/toh_mono"
  elif command -v aarch64-linux-gnu-gcc >/dev/null 2>&1; then
    echo "[1/4] Cross-compiling toh_mono via aarch64-linux-gnu-gcc..."
    aarch64-linux-gnu-gcc -O2 -s \
      "$ROOT/tools/toh_mono/toh_mono.c" -ldl \
      -o "$ROOT/port/terrorofhemasaurus/toh_mono"
  else
    echo "Error: zig or aarch64-linux-gnu-gcc required to build toh_mono." >&2
    exit 1
  fi
else
  echo "[1/4] Using prebuilt toh_mono ARM64 launcher"
fi

# 2. Build TohPortHelper.dll and TohPatcher
echo "[2/4] Building TohPortHelper.dll and TohPatcher..."
"$DOTNET" build "$ROOT/tools/TohPortHelper/TohPortHelper.csproj" \
  -c Release -p:GameDir="$GAME_SRC" -v minimal
"$DOTNET" build "$ROOT/tools/TohPatcher/TohPatcher.csproj" \
  -c Release -v minimal

# 3. Assemble clean PortMaster folder
echo "[3/4] Assembling PortMaster package in $OUT_DIR..."
rm -rf "$OUT_DIR"
mkdir -p "$OUT_DIR/terrorofhemasaurus/gamedata" \
         "$OUT_DIR/terrorofhemasaurus/libs.aarch64" \
         "$OUT_DIR/terrorofhemasaurus/licenses"

cp "$ROOT/port/Terror of Hemasaurus.sh" "$OUT_DIR/"
chmod +x "$OUT_DIR/Terror of Hemasaurus.sh"
cp "$ROOT/port/terrorofhemasaurus/toh_mono" "$OUT_DIR/terrorofhemasaurus/"
chmod +x "$OUT_DIR/terrorofhemasaurus/toh_mono"
cp "$ROOT/port/terrorofhemasaurus/port.json" \
   "$ROOT/port/terrorofhemasaurus/gameinfo.xml" \
   "$ROOT/port/terrorofhemasaurus/cover.png" \
   "$ROOT/port/terrorofhemasaurus/screenshot.png" \
   "$OUT_DIR/terrorofhemasaurus/"
cp "$ROOT/port/terrorofhemasaurus/libs.aarch64/libopenal.so.1" \
   "$OUT_DIR/terrorofhemasaurus/libs.aarch64/"
cp "$ROOT/port/terrorofhemasaurus/licenses/"* \
   "$OUT_DIR/terrorofhemasaurus/licenses/"
cp "$ROOT/port/terrorofhemasaurus/gamedata/MonoGame.Framework.dll.config" \
   "$ROOT/port/terrorofhemasaurus/gamedata/TerrorOfHemasaurus.exe.config" \
   "$OUT_DIR/terrorofhemasaurus/gamedata/"
cp "$ROOT/tools/TohPortHelper/bin/Release/netstandard2.0/TohPortHelper.dll" \
   "$OUT_DIR/terrorofhemasaurus/gamedata/"

# Copy required Steam game assets and unmodified runtime DLLs (no .pdb/.xml/.dylib/steam_api64)
GD="$OUT_DIR/terrorofhemasaurus/gamedata"
for dir in Content Stages Story Text; do
  cp -a "$GAME_SRC/$dir" "$GD/"
done
for dll in "DebugView MonoGame.dll" "Facepunch.Steamworks.Win64.dll" "FarseerPhysics MonoGame.dll" "KFFramework.dll" "System.Numerics.Vectors.dll"; do
  cp -a "$GAME_SRC/$dll" "$GD/"
done

# 4. Patch TerrorOfHemasaurus.exe & MonoGame.Framework.dll (Native OpenGL ES 3.0 + optimizations)
echo "[4/4] Patching TerrorOfHemasaurus.exe and MonoGame.Framework.dll..."
"$DOTNET" run --project "$ROOT/tools/TohPatcher/TohPatcher.csproj" -c Release --no-build -- \
  "$GAME_SRC/TerrorOfHemasaurus.exe" \
  "$GD/TohPortHelper.dll" \
  "$GD/TerrorOfHemasaurus.exe" \
  "$GAME_SRC/MonoGame.Framework.dll" \
  "$GD/MonoGame.Framework.dll"

# Optionally bundle pre-compiled ARM64 LLVM-AOT .so files
if [ -n "$AOT_DIR" ] && [ -d "$AOT_DIR" ]; then
  echo "[AOT] Copying pre-compiled ARM64 LLVM-AOT .so libraries from $AOT_DIR..."
  for so in "FarseerPhysics MonoGame.dll.so" "KFFramework.dll.so" "MonoGame.Framework.dll.so" "TerrorOfHemasaurus.exe.so" "TohPortHelper.dll.so"; do
    if [ -f "$AOT_DIR/$so" ]; then
      cp -a "$AOT_DIR/$so" "$GD/"
    fi
  done
fi

echo ""
echo "Done! Port assembled at: $OUT_DIR"
du -sh "$OUT_DIR"
