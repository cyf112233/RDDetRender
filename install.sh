#!/bin/sh
# install.sh - RD DetRender installer for macOS and Linux.
#
#   curl -fsSL https://raw.githubusercontent.com/cyf112233/RDDetRender/main/install.sh | sh
#
#   ./install.sh                       # auto-detect Rhythm Doctor
#   ./install.sh --game-dir "/path/Rhythm Doctor"
#   ./install.sh --from-zip ./dist/RDDetRender-1.2.0-jvm.zip
#   ./install.sh --repo someone/rd-detrender --version 1.2.0
#
# Platforms
#   Linux / macOS only have the JVM panel (panel-jvm): a GraalVM native image and a jpackage
#   app image are per-OS artefacts. This script therefore needs Java 21+ and ffmpeg on PATH.
#
# What it installs
#   BepInEx 5.4.23.6 (platform build) + the in-memory IL patcher + the renderer as a BepInEx
#   plugin + panel-jvm. Rhythm Doctor_Data is never modified: BepInEx patches at load time.
#
# Uninstall: ./uninstall.sh --game-dir "/path/Rhythm Doctor"

set -eu

REPO_DEFAULT="cyf112233/RDDetRender"
APP_VERSION="1.2.0"
BEPINEX_VERSION="5.4.23.6"

REPO="$REPO_DEFAULT"
VERSION="latest"
GAME_DIR=""
FROM_ZIP=""
ASSUME_YES=0

say()  { printf '==> %s\n' "$1"; }
ok()   { printf '    %s\n' "$1"; }
warn() { printf '    %s\n' "$1" >&2; }
die()  { printf 'ERROR: %s\n' "$1" >&2; exit 1; }

usage() {
    sed -n '2,30p' "$0" | sed 's/^# \{0,1\}//'
    exit 0
}

while [ $# -gt 0 ]; do
    case "$1" in
        --game-dir)  GAME_DIR="$2"; shift 2 ;;
        --game-dir=*) GAME_DIR="${1#*=}"; shift ;;
        --repo)      REPO="$2"; shift 2 ;;
        --repo=*)    REPO="${1#*=}"; shift ;;
        --version)   VERSION="$2"; shift 2 ;;
        --version=*) VERSION="${1#*=}"; shift ;;
        --from-zip)  FROM_ZIP="$2"; shift 2 ;;
        --from-zip=*) FROM_ZIP="${1#*=}"; shift ;;
        -y|--yes)    ASSUME_YES=1; shift ;;
        -h|--help)   usage ;;
        *) die "unknown option: $1 (try --help)" ;;
    esac
done

printf '\n  RD DetRender installer\n  deterministic offline renderer for the Rhythm Doctor level editor\n\n'

# ---------------------------------------------------------------------------------------------
# 0. platform
# ---------------------------------------------------------------------------------------------
OS_NAME=$(uname -s)
case "$OS_NAME" in
    Darwin) PLATFORM=macos; BEPINEX_ASSET="BepInEx_macos_universal_$BEPINEX_VERSION.zip" ;;
    Linux)  PLATFORM=linux; BEPINEX_ASSET="BepInEx_linux_x64_$BEPINEX_VERSION.zip" ;;
    *) die "unsupported platform: $OS_NAME (Windows users: run install.ps1 in PowerShell)" ;;
esac

for tool in curl unzip tar; do
    command -v "$tool" >/dev/null 2>&1 || die "'$tool' is required"
done

# ---------------------------------------------------------------------------------------------
# 1. game folder
# ---------------------------------------------------------------------------------------------
find_game() {
    for c in \
        "$HOME/Library/Application Support/Steam/steamapps/common/Rhythm Doctor" \
        "$HOME/Library/Application Support/Steam/SteamApps/common/Rhythm Doctor" \
        "$HOME/.steam/steam/steamapps/common/Rhythm Doctor" \
        "$HOME/.steam/root/steamapps/common/Rhythm Doctor" \
        "$HOME/.local/share/Steam/steamapps/common/Rhythm Doctor" \
        "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Rhythm Doctor" \
        "/usr/local/share/steam/steamapps/common/Rhythm Doctor"
    do
        if [ -d "$c" ]; then printf '%s\n' "$c"; return 0; fi
    done

    # secondary Steam libraries listed in libraryfolders.vdf
    for vdf in \
        "$HOME/.steam/steam/steamapps/libraryfolders.vdf" \
        "$HOME/.local/share/Steam/steamapps/libraryfolders.vdf" \
        "$HOME/Library/Application Support/Steam/steamapps/libraryfolders.vdf"
    do
        [ -f "$vdf" ] || continue
        while IFS= read -r lib; do
            if [ -d "$lib/steamapps/common/Rhythm Doctor" ]; then
                printf '%s\n' "$lib/steamapps/common/Rhythm Doctor"; return 0
            fi
        done <<EOF
$(sed -n 's/.*"path"[[:space:]]*"\(.*\)".*/\1/p' "$vdf")
EOF
    done
    return 1
}

if [ -z "$GAME_DIR" ]; then
    say 'Looking for Rhythm Doctor'
    GAME_DIR=$(find_game) || die 'Rhythm Doctor was not found. Pass --game-dir "/path/to/Rhythm Doctor".'
fi
GAME_DIR=${GAME_DIR%/}
[ -d "$GAME_DIR" ] || die "no such folder: $GAME_DIR"

if [ "$PLATFORM" = macos ]; then
    [ -d "$GAME_DIR/Rhythm Doctor.app" ] || die "'$GAME_DIR' does not contain Rhythm Doctor.app"
    BEP_DIR="$GAME_DIR/Rhythm Doctor.app/Contents/MacOS"
    MANAGED="$GAME_DIR/Rhythm Doctor.app/Contents/Resources/Data/Managed"
else
    [ -f "$GAME_DIR/Rhythm Doctor_Data/Managed/Assembly-CSharp.dll" ] || \
        die "'$GAME_DIR' does not look like Rhythm Doctor (no Rhythm Doctor_Data/Managed)"
    BEP_DIR="$GAME_DIR"
    MANAGED="$GAME_DIR/Rhythm Doctor_Data/Managed"
fi
ok "$GAME_DIR"

if pgrep -f 'Rhythm Doctor' >/dev/null 2>&1; then
    die 'Rhythm Doctor is running. Close it first.'
fi

# ---------------------------------------------------------------------------------------------
# 2. runtime prerequisites
# ---------------------------------------------------------------------------------------------
say 'Checking Java'
JAVA_BIN=""
if [ -n "${JAVA_HOME:-}" ] && [ -x "$JAVA_HOME/bin/java" ]; then
    JAVA_BIN="$JAVA_HOME/bin/java"
elif command -v java >/dev/null 2>&1; then
    JAVA_BIN=$(command -v java)
fi
if [ -z "$JAVA_BIN" ]; then
    warn 'Java 21+ not found - the panel will not start.'
    warn '  macOS: brew install openjdk@21'
    warn '  Linux: sudo apt install openjdk-21-jdk  /  sudo dnf install java-21-openjdk'
else
    JV=$("$JAVA_BIN" -version 2>&1 | sed -n 's/.*version "\([0-9][0-9]*\).*/\1/p' | head -n1)
    if [ -n "$JV" ] && [ "$JV" -lt 21 ]; then
        warn "Java $JV found, but the panel needs 21+ (set JAVA_HOME to a newer JDK)."
    else
        ok "java $JV ($JAVA_BIN)"
    fi
fi

if command -v ffmpeg >/dev/null 2>&1; then
    ok "ffmpeg $(ffmpeg -version 2>/dev/null | head -n1 | cut -d' ' -f1-3)"
else
    warn 'ffmpeg not found - rendering is MP4-only, so it will refuse to start.'
    warn '  macOS: brew install ffmpeg'
    warn '  Linux: sudo apt install ffmpeg  /  sudo dnf install ffmpeg'
fi

# ---------------------------------------------------------------------------------------------
# 3. payload
# ---------------------------------------------------------------------------------------------
TMP=$(mktemp -d "${TMPDIR:-/tmp}/rddetrender.XXXXXX")
cleanup() { rm -rf "$TMP"; }
trap cleanup EXIT INT TERM

MOD_ASSET="RDDetRender-$APP_VERSION-jvm.zip"

if [ -n "$FROM_ZIP" ]; then
    say 'Using the local package'
    [ -f "$FROM_ZIP" ] || die "not found: $FROM_ZIP"
    cp "$FROM_ZIP" "$TMP/$MOD_ASSET"
else
    if [ "$VERSION" = latest ]; then
        URLS="https://github.com/$REPO/releases/latest/download/$MOD_ASSET https://gh-proxy.com/https://github.com/$REPO/releases/latest/download/$MOD_ASSET"
    else
        URLS="https://github.com/$REPO/releases/download/v$VERSION/$MOD_ASSET https://gh-proxy.com/https://github.com/$REPO/releases/download/v$VERSION/$MOD_ASSET"
    fi
    say "Downloading $MOD_ASSET"
    fetched=0
    for u in $URLS; do
        printf '    GET %s\n' "$u"
        if curl -fsSL --retry 3 --connect-timeout 20 --max-time 900 -o "$TMP/$MOD_ASSET" "$u"; then
            fetched=1; break
        fi
        warn "failed: $u"
    done
    [ "$fetched" = 1 ] || die "could not download $MOD_ASSET from $REPO (check the release, or use --from-zip)"
    ok "downloaded $(wc -c < "$TMP/$MOD_ASSET" | tr -d ' ') bytes"
fi

say 'Extracting'
mkdir -p "$TMP/mod"
unzip -q "$TMP/$MOD_ASSET" -d "$TMP/mod"

# ---------------------------------------------------------------------------------------------
# 4. BepInEx (skipped when already present)
# ---------------------------------------------------------------------------------------------
if [ -f "$BEP_DIR/BepInEx/core/BepInEx.dll" ]; then
    ok 'BepInEx already installed'
else
    say "Installing BepInEx $BEPINEX_VERSION ($PLATFORM)"
    for u in \
        "https://github.com/BepInEx/BepInEx/releases/download/v$BEPINEX_VERSION/$BEPINEX_ASSET" \
        "https://gh-proxy.com/https://github.com/BepInEx/BepInEx/releases/download/v$BEPINEX_VERSION/$BEPINEX_ASSET"
    do
        if curl -fsSL --retry 3 --connect-timeout 20 --max-time 600 -o "$TMP/bepinex.zip" "$u"; then break; fi
        warn "failed: $u"
    done
    [ -s "$TMP/bepinex.zip" ] || die 'could not download BepInEx'
    mkdir -p "$TMP/bep" && unzip -q "$TMP/bepinex.zip" -d "$TMP/bep"
    ( cd "$TMP/bep" && tar cf - . ) | ( cd "$BEP_DIR" && tar xf - )
    chmod +x "$BEP_DIR/run_bepinex.sh" 2>/dev/null || true
    ok "BepInEx -> $BEP_DIR"
fi

# ---------------------------------------------------------------------------------------------
# 5. mod + panel
# ---------------------------------------------------------------------------------------------
say 'Installing RD DetRender'
mkdir -p "$BEP_DIR/BepInEx/patchers" "$BEP_DIR/BepInEx/plugins" "$BEP_DIR/DetRender"

if [ -d "$TMP/mod/BepInEx/patchers/RDDetRender" ]; then
    rm -rf "$BEP_DIR/BepInEx/patchers/RDDetRender"
    cp -R "$TMP/mod/BepInEx/patchers/RDDetRender" "$BEP_DIR/BepInEx/patchers/"
    ok 'IL patcher installed'
fi

if [ -d "$TMP/mod/BepInEx/plugins/RDDetRender" ]; then
    rm -rf "$BEP_DIR/BepInEx/plugins/RDDetRender"
    cp -R "$TMP/mod/BepInEx/plugins/RDDetRender" "$BEP_DIR/BepInEx/plugins/"
    ok 'renderer installed (BepInEx plugin entry point)'
fi

if [ -d "$TMP/mod/DetRender/panel-jvm" ]; then
    rm -rf "$BEP_DIR/DetRender/panel-jvm"
    cp -R "$TMP/mod/DetRender/panel-jvm" "$BEP_DIR/DetRender/"
    chmod +x "$GAME_DIR/DetRender/panel-jvm/run.sh" 2>/dev/null || true
    ok 'JVM panel installed'
fi

# ---------------------------------------------------------------------------------------------
# 6. point run_bepinex.sh at the game
# ---------------------------------------------------------------------------------------------
RUNNER="$BEP_DIR/run_bepinex.sh"
if [ -f "$RUNNER" ]; then
    if [ "$PLATFORM" = macos ]; then
        EXEC_NAME="Rhythm Doctor.app"
    else
        EXEC_NAME=""
        for cand in "Rhythm Doctor.x86_64" "Rhythm Doctor" "RhythmDoctor.x86_64"; do
            if [ -f "$GAME_DIR/$cand" ]; then EXEC_NAME="$cand"; break; fi
        done
        if [ -z "$EXEC_NAME" ]; then
            EXEC_NAME=$(cd "$GAME_DIR" && ls -1 | grep -E '^Rhythm Doctor' | grep -v '\.' | head -n1 || true)
        fi
    fi
    if [ -n "$EXEC_NAME" ]; then
        tmpf="$TMP/runner.sh"
        sed "s|^executable_name=.*|executable_name=\"$EXEC_NAME\"|" "$RUNNER" > "$tmpf"
        mv "$tmpf" "$RUNNER"
        chmod +x "$RUNNER"
        ok "run_bepinex.sh -> executable_name=\"$EXEC_NAME\""
    else
        warn 'could not detect the game executable; set executable_name in run_bepinex.sh by hand'
    fi
fi

# ---------------------------------------------------------------------------------------------
# 7. verify
# ---------------------------------------------------------------------------------------------
say 'Checking the installation'
missing=0
check() {
    if [ -e "$1" ]; then ok "$2"; else warn "missing: $2"; missing=$((missing + 1)); fi
}
check "$BEP_DIR/BepInEx/core/BepInEx.dll" 'BepInEx core'
check "$BEP_DIR/BepInEx/patchers/RDDetRender/RDDetRender.CecilPatcher.dll" 'IL patcher'
check "$BEP_DIR/BepInEx/plugins/RDDetRender/RDDetRender.dll" 'renderer'
check "$BEP_DIR/DetRender/panel-jvm/libs" 'JVM panel'

printf '\n'
if [ "$missing" -gt 0 ]; then
    printf 'Installed with %s warning(s).\n' "$missing"
else
    printf 'Installed.\n'
fi

if [ "$PLATFORM" = macos ]; then
    printf 'Start the game with:\n  "%s/run_bepinex.sh"\n\n' "$BEP_DIR"
else
    printf 'Start the game with:\n  "%s/run_bepinex.sh"\n\n' "$RUNNER"
    printf 'Steam: set the launch options to\n  "%s/run_bepinex.sh" %%command%%\n\n' "$RUNNER"
fi
printf 'Then: level editor -> top-left menu -> Deterministic Render\n'
printf 'Log : %s/DetRender/log.txt\n' "$BEP_DIR"
printf 'Remove: sh uninstall.sh --game-dir "%s"\n\n' "$GAME_DIR"
