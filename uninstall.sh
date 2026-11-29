#!/bin/sh
# uninstall.sh - removes RD DetRender on macOS / Linux.
#
#   sh uninstall.sh                       # auto-detect Rhythm Doctor
#   sh uninstall.sh --game-dir "/path/Rhythm Doctor"
#   sh uninstall.sh --remove-loader       # also delete BepInEx itself
#
# Rhythm Doctor_Data is never modified by this mod, so nothing has to be verified by Steam.

set -eu

GAME_DIR=""
REMOVE_LOADER=0

say()  { printf '==> %s\n' "$1"; }
ok()   { printf '    %s\n' "$1"; }
warn() { printf '    %s\n' "$1" >&2; }
die()  { printf 'ERROR: %s\n' "$1" >&2; exit 1; }

while [ $# -gt 0 ]; do
    case "$1" in
        --game-dir)   GAME_DIR="$2"; shift 2 ;;
        --game-dir=*) GAME_DIR="${1#*=}"; shift ;;
        --remove-loader) REMOVE_LOADER=1; shift ;;
        -h|--help) sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) die "unknown option: $1" ;;
    esac
done

OS_NAME=$(uname -s)
case "$OS_NAME" in
    Darwin) PLATFORM=macos ;;
    Linux)  PLATFORM=linux ;;
    *) die "unsupported platform: $OS_NAME" ;;
esac

if [ -z "$GAME_DIR" ]; then
    for c in \
        "$HOME/Library/Application Support/Steam/steamapps/common/Rhythm Doctor" \
        "$HOME/.steam/steam/steamapps/common/Rhythm Doctor" \
        "$HOME/.local/share/Steam/steamapps/common/Rhythm Doctor" \
        "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Rhythm Doctor"
    do
        if [ -d "$c" ]; then GAME_DIR="$c"; break; fi
    done
fi
[ -n "$GAME_DIR" ] || die 'Rhythm Doctor not found. Pass --game-dir "/path/to/Rhythm Doctor".'
GAME_DIR=${GAME_DIR%/}

if [ "$PLATFORM" = macos ]; then
    BEP_DIR="$GAME_DIR/Rhythm Doctor.app/Contents/MacOS"
else
    BEP_DIR="$GAME_DIR"
fi

if pgrep -f 'Rhythm Doctor' >/dev/null 2>&1; then
    die 'Rhythm Doctor is running. Close it first.'
fi

say 'Removing RD DetRender'
for d in "$BEP_DIR/BepInEx/patchers/RDDetRender" "$BEP_DIR/BepInEx/plugins/RDDetRender" "$BEP_DIR/DetRender/panel-jvm"; do
    if [ -e "$d" ]; then rm -rf "$d"; ok "removed $d"; else warn "not installed: $d"; fi
done

if [ "$REMOVE_LOADER" = 1 ]; then
    for f in "$BEP_DIR/BepInEx" "$BEP_DIR/run_bepinex.sh" "$BEP_DIR/.doorstop_version" "$BEP_DIR/libdoorstop.so" "$BEP_DIR/libdoorstop.dylib"; do
        if [ -e "$f" ]; then rm -rf "$f"; ok "removed $f"; fi
    done
elif [ -d "$BEP_DIR/BepInEx" ]; then
    printf '\n    BepInEx itself is still installed (harmless without plugins).\n'
    printf '    Re-run with --remove-loader to delete it too.\n'
fi

printf '\n    Render output (~/Documents/Rhythm Doctor/DetRender) was left untouched.\n'
