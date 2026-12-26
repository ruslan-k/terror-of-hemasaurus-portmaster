#!/bin/bash

XDG_DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}

if [ -d "/opt/system/Tools/PortMaster/" ]; then
  controlfolder="/opt/system/Tools/PortMaster"
elif [ -d "/opt/tools/PortMaster/" ]; then
  controlfolder="/opt/tools/PortMaster"
elif [ -d "$XDG_DATA_HOME/PortMaster/" ]; then
  controlfolder="$XDG_DATA_HOME/PortMaster"
else
  controlfolder="/roms/ports/PortMaster"
fi

source "$controlfolder/control.txt"
[ -f "${controlfolder}/mod_${CFW_NAME}.txt" ] && source "${controlfolder}/mod_${CFW_NAME}.txt"
get_controls

GAMEDIR="/$directory/ports/terrorofhemasaurus"
GAMEDATA="$GAMEDIR/gamedata"

> "$GAMEDIR/log.txt" && exec > >(tee "$GAMEDIR/log.txt") 2>&1

cd "$GAMEDATA" || { echo "ERROR: Missing gamedata directory: $GAMEDATA"; exit 1; }

# Mount PortMaster Mono 6.12 ARM64 runtime
monodir="$HOME/mono"
monofile="$controlfolder/libs/mono-6.12.0.122-aarch64.squashfs"
if [ ! -f "$monofile" ] && [ -f "/$directory/ports/PortMaster/libs/mono-6.12.0.122-aarch64.squashfs" ]; then
  monofile="/$directory/ports/PortMaster/libs/mono-6.12.0.122-aarch64.squashfs"
fi
if [ ! -f "$monofile" ]; then
  echo "ERROR: Mono runtime not found: $monofile"
  exit 1
fi

$ESUDO mkdir -p "$monodir"
$ESUDO umount "$monodir" 2>/dev/null || true
$ESUDO mount -t squashfs -o loop "$monofile" "$monodir"

cleanup_mono() {
  $ESUDO umount "$monodir" 2>/dev/null || true
}
trap cleanup_mono EXIT

# Bind saves and video config onto exFAT port folder (zero $HOME leaks)
mkdir -p "$GAMEDIR/savedata"
bind_directories ~/.config/Digerati/TerrorOfHemasaurus "$GAMEDIR/savedata"

# MonoGame.Framework.dll is patched to native OpenGL ES 3.0 (zero gl4es overhead)
export LD_LIBRARY_PATH="$GAMEDIR/libs.aarch64${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}:$monodir/lib"
export PATH="$monodir/bin:$PATH"
export MONO_IOMAP=all
export MONO_CFG_DIR="$monodir/etc"
sed "s|\$mono_libdir|$monodir/lib|g" "$monodir/etc/mono/config" > /tmp/toh_mono.config
export MONO_CONFIG=/tmp/toh_mono.config
export MONO_PATH="$GAMEDATA:$monodir/lib/mono/4.5"
export SDL_NO_SIGNAL_HANDLERS=1
export SDL_GAMECONTROLLERCONFIG="$sdl_controllerconfig"

# Native MonoGame SDL2 gamepad input; gptokeyb provides Select+Start exit hotkey
$GPTOKEYB "toh_mono" &
pm_platform_helper "$GAMEDIR/toh_mono"

# Launch Mono via Mesa-safe wrapper (uses pre-compiled LLVM AOT .so libraries when present)
"$GAMEDIR/toh_mono" "$monodir" --optimize=all "$GAMEDATA/TerrorOfHemasaurus.exe"

pm_finish
