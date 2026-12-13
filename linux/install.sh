#!/bin/sh
set -eu

# Non-root XDG user installer for One Click Hotspot (Linux).
# Verifies release binaries against SHA256SUMS-linux.txt before installation.

APP_NAME="oneclick-hotspot"
GUI_NAME="oneclick-hotspot-gui"
CHECKSUM_FILE="SHA256SUMS-linux.txt"

if [ "$(id -u)" -eq 0 ]; then
    printf '%s\n' "Refusing to run user installer as root. Run as your normal user account." >&2
    exit 1
fi

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
SRC_DIR="${1:-$SCRIPT_DIR}"

XDG_BIN_HOME="${XDG_BIN_HOME:-$HOME/.local/bin}"
XDG_DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
XDG_CONFIG_HOME="${XDG_CONFIG_HOME:-$HOME/.config}"
APPLICATIONS_DIR="$XDG_DATA_HOME/applications"
SYSTEMD_USER_DIR="$XDG_CONFIG_HOME/systemd/user"

if command -v sha256sum >/dev/null 2>&1; then
    SHA_CMD="sha256sum"
elif command -v shasum >/dev/null 2>&1; then
    SHA_CMD="shasum -a 256"
else
    printf '%s\n' "Error: sha256sum or shasum is required to verify binary integrity." >&2
    exit 1
fi

verify_sha256() {
    file_path="$1"
    file_name="$2"
    sums_path="$3"

    expected=$(awk -v target="$file_name" '$2 == target || $2 == ("*" target) { print $1; exit }' "$sums_path")
    if [ -z "$expected" ]; then
        printf 'Error: %s not found in %s\n' "$file_name" "$sums_path" >&2
        exit 1
    fi
    actual=$($SHA_CMD "$file_path" | awk '{ print $1 }')
    if [ "$actual" != "$expected" ]; then
        printf 'Error: SHA-256 mismatch for %s\n  expected: %s\n  actual:   %s\n' \
            "$file_name" "$expected" "$actual" >&2
        exit 1
    fi
}

SUMS_PATH="$SRC_DIR/$CHECKSUM_FILE"
CLI_SRC="$SRC_DIR/$APP_NAME"
GUI_SRC="$SRC_DIR/$GUI_NAME"

if [ ! -f "$SUMS_PATH" ]; then
    printf 'Error: missing checksum manifest: %s\n' "$SUMS_PATH" >&2
    exit 1
fi
if [ ! -f "$CLI_SRC" ]; then
    printf 'Error: missing binary: %s\n' "$CLI_SRC" >&2
    exit 1
fi

verify_sha256 "$CLI_SRC" "$APP_NAME" "$SUMS_PATH"
if [ -f "$GUI_SRC" ]; then
    verify_sha256 "$GUI_SRC" "$GUI_NAME" "$SUMS_PATH"
fi

mkdir -p "$XDG_BIN_HOME" "$APPLICATIONS_DIR" "$SYSTEMD_USER_DIR"

install -m 0755 "$CLI_SRC" "$XDG_BIN_HOME/$APP_NAME"
if [ -f "$GUI_SRC" ]; then
    install -m 0755 "$GUI_SRC" "$XDG_BIN_HOME/$GUI_NAME"
fi

DESKTOP_SRC="$SRC_DIR/packaging/oneclick-hotspot.desktop"
if [ -f "$DESKTOP_SRC" ]; then
    sed \
        -e "s|^Exec=oneclick-hotspot-gui|Exec=$XDG_BIN_HOME/$GUI_NAME|" \
        -e "s|^TryExec=oneclick-hotspot-gui|TryExec=$XDG_BIN_HOME/$GUI_NAME|" \
        -e "s|^Exec=oneclick-hotspot |Exec=$XDG_BIN_HOME/$APP_NAME |" \
        "$DESKTOP_SRC" > "$APPLICATIONS_DIR/oneclick-hotspot.desktop"
    chmod 0644 "$APPLICATIONS_DIR/oneclick-hotspot.desktop"
fi

SERVICE_SRC="$SRC_DIR/packaging/oneclick-hotspot.service"
if [ -f "$SERVICE_SRC" ]; then
    sed "s|^ExecStart=.*|ExecStart=$XDG_BIN_HOME/$APP_NAME --tray|" \
        "$SERVICE_SRC" > "$SYSTEMD_USER_DIR/oneclick-hotspot.service"
    chmod 0644 "$SYSTEMD_USER_DIR/oneclick-hotspot.service"
fi

if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "$APPLICATIONS_DIR" >/dev/null 2>&1 || true
fi

printf '%s\n' "Installed One Click Hotspot into $XDG_BIN_HOME"
printf '%s\n' "Optional: enable user background daemon with:"
printf '%s\n' "  systemctl --user daemon-reload && systemctl --user enable --now oneclick-hotspot.service"
printf '%s\n' "Optional: for one-click Polkit repairs (prompts for admin authentication and caches briefly via auth_admin_keep), install a root-owned binary and policy:"
printf '%s\n' "  sudo install -o root -g root -m 0755 \"$XDG_BIN_HOME/oneclick-hotspot\" /usr/local/bin/oneclick-hotspot"
printf '%s\n' "  sudo install -o root -g root -m 0644 \"$SRC_DIR/packaging/io.github.slowcooker648.oneclickhotspot.policy\" /usr/share/polkit-1/actions/"
