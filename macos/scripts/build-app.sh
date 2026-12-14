#!/usr/bin/env bash
set -euo pipefail

VERSION="1.3.9"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MACOS_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
REPO_ROOT="$(cd "${MACOS_DIR}/.." && pwd)"
OUT_DIR="${OUT_DIR:-${MACOS_DIR}/dist}"

echo "==> Building static Rust core (libhotspot_core.a) for One Click Hotspot ${VERSION}"
cargo rustc \
    --manifest-path "${REPO_ROOT}/native/Cargo.toml" \
    --locked \
    --release \
    --lib \
    --crate-type staticlib

export HOTSPOT_CORE_LIB_DIR="${REPO_ROOT}/native/target/release"
if [[ ! -f "${HOTSPOT_CORE_LIB_DIR}/libhotspot_core.a" ]]; then
    echo "error: expected static archive at ${HOTSPOT_CORE_LIB_DIR}/libhotspot_core.a" >&2
    exit 1
fi

echo "==> Building Swift release targets (OneClickHotspotApp & OneClickHotspotHelper)"
swift build --package-path "${MACOS_DIR}" -c release

BIN_DIR="$(swift build --package-path "${MACOS_DIR}" -c release --show-bin-path)"
APP_BIN="${BIN_DIR}/OneClickHotspotApp"
HELPER_BIN="${BIN_DIR}/OneClickHotspotHelper"

if [[ ! -x "${APP_BIN}" ]]; then
    echo "error: missing built executable ${APP_BIN}" >&2
    exit 1
fi
if [[ ! -x "${HELPER_BIN}" ]]; then
    echo "error: missing built executable ${HELPER_BIN}" >&2
    exit 1
fi

APP_BUNDLE="${OUT_DIR}/One Click Hotspot.app"
ZIP_NAME="OneClickHotspot-macos.zip"
ZIP_PATH="${OUT_DIR}/${ZIP_NAME}"
SUMS_PATH="${OUT_DIR}/SHA256SUMS-macos.txt"

echo "==> Assembling ${APP_BUNDLE}"
rm -rf "${APP_BUNDLE}" "${ZIP_PATH}" "${SUMS_PATH}"
mkdir -p \
    "${APP_BUNDLE}/Contents/MacOS" \
    "${APP_BUNDLE}/Contents/Helpers" \
    "${APP_BUNDLE}/Contents/Library/LaunchDaemons" \
    "${APP_BUNDLE}/Contents/Resources"

cp "${MACOS_DIR}/Resources/Info.plist" "${APP_BUNDLE}/Contents/Info.plist"
cp "${MACOS_DIR}/Resources/io.github.slowcooker648.oneclickhotspot.helper.plist" \
    "${APP_BUNDLE}/Contents/Library/LaunchDaemons/io.github.slowcooker648.oneclickhotspot.helper.plist"
cp "${APP_BIN}" "${APP_BUNDLE}/Contents/MacOS/OneClickHotspotApp"
cp "${HELPER_BIN}" "${APP_BUNDLE}/Contents/Helpers/oneclick-hotspot-helper"
chmod 0644 \
    "${APP_BUNDLE}/Contents/Info.plist" \
    "${APP_BUNDLE}/Contents/Library/LaunchDaemons/io.github.slowcooker648.oneclickhotspot.helper.plist"
chmod 0755 \
    "${APP_BUNDLE}/Contents/MacOS/OneClickHotspotApp" \
    "${APP_BUNDLE}/Contents/Helpers/oneclick-hotspot-helper"

if [[ -f "${REPO_ROOT}/docs/THIRD-PARTY-NOTICES.txt" ]]; then
    cp "${REPO_ROOT}/docs/THIRD-PARTY-NOTICES.txt" "${APP_BUNDLE}/Contents/Resources/THIRD-PARTY-NOTICES.txt"
fi

CODESIGN_IDENTITY="${CODESIGN_IDENTITY:--}"
echo "==> Code signing bundle inside-out (identity: ${CODESIGN_IDENTITY})"
codesign --force --sign "${CODESIGN_IDENTITY}" \
    --identifier "io.github.slowcooker648.oneclickhotspot.helper" \
    "${APP_BUNDLE}/Contents/Helpers/oneclick-hotspot-helper"
codesign --force --sign "${CODESIGN_IDENTITY}" \
    "${APP_BUNDLE}"

echo "==> Packaging ${ZIP_PATH}"
ditto -c -k --sequesterRsrc --keepParent "${APP_BUNDLE}" "${ZIP_PATH}"

echo "==> Writing ${SUMS_PATH}"
(
    cd "${OUT_DIR}"
    shasum -a 256 "${ZIP_NAME}" > "$(basename "${SUMS_PATH}")"
)

cat "${SUMS_PATH}"
echo "==> Done."
