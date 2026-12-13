# One Click Hotspot for macOS (v1.3.8)

Native macOS 13+ (Ventura, Sonoma, Sequoia) port of **One Click Hotspot**, built with Swift 5.9+, AppKit, CoreWLAN, SystemConfiguration, Network, and the shared Rust `hotspot-core` static library (zero external Swift dependencies).

## Important macOS Hardware & Privacy Notes

### Single-Radio Uplink Requirement
macOS's built-in Wi-Fi interface (`en0`) **cannot** act as both a Wi-Fi client and an Internet Sharing Wi-Fi access point (SoftAP) simultaneously.

To share your internet connection over Wi-Fi on macOS, connect one of the following uplinks:
- Built-in or USB/Thunderbolt Ethernet
- iPhone or iPad USB tethering
- A secondary USB Wi-Fi adapter

If only built-in Wi-Fi is connected, One Click Hotspot explicitly refuses to start and explains why rather than silently failing or breaking your Wi-Fi connection.

### macOS 14+ Location Services Note
Starting with macOS 14 (Sonoma), Apple restricts `CoreWLAN` from reading the currently joined Wi-Fi SSID and BSSID unless Location Services permission is granted.
- Internet Sharing does **not** require Location Services to run.
- One Click Hotspot never uses the removed private `airport` CLI tool.
- If macOS redacts SSID/BSSID, **Diagnose** reports a warning with a direct link to **System Settings → Privacy & Security → Location Services**.

### Background Helper Approval (`SMAppService.daemon`)
Modifying macOS Internet Sharing (`com.apple.nat.plist` and `launchd`) requires root privileges. One Click Hotspot embeds a dedicated `SMAppService.daemon` helper (`Contents/Library/LaunchDaemons/io.github.slowcooker648.oneclickhotspot.helper.plist`) that runs `Contents/Helpers/oneclick-hotspot-helper --daemon`.
- Launch the app from `One Click Hotspot.app` so macOS can register the background helper.
- On first use on macOS 13+, approve One Click Hotspot's background item in **System Settings → General → Login Items** when prompted, then try turning the hotspot on again.
- The helper daemon listens on a root-owned local Unix domain socket (`/var/run/io.github.slowcooker648.oneclickhotspot.helper.sock`) and authenticates every caller via peer UID/PID/audit token, executable bundle path, and `Security` code-signature validation; the app verifies `getpeereid == 0` before sending any credentials.

### Code Signing Note
Release builds produced locally by `scripts/build-app.sh` are signed inside-out (helper binary first, then the `.app` bundle) using ad-hoc signing (`CODESIGN_IDENTITY="-"`) by default, or with your Apple Developer ID certificate when `CODESIGN_IDENTITY` is set. On first launch of an ad-hoc build, macOS Gatekeeper may ask you to allow the app in **System Settings → Privacy & Security** (or via Control-click → Open).

### Privacy Safeguards
- **Screen capture protection:** `window.sharingType = .none` whenever the Wi-Fi password or QR code is revealed (restored to `.readOnly` once both are hidden).
- **30-second secret auto-hide:** Revealed password and QR code hide together after 30 seconds or when the app/window loses focus; QR pixel buffers are scrubbed with `memset_s`.
- **Private clipboard:** **Copy Password** sets `org.nspasteboard.ConcealedType` and `org.nspasteboard.TransientType` and automatically clears the pasteboard after 60 seconds, on sleep, or on quit if unchanged.
- **No plaintext secrets on disk or argv:** Passwords are stored in Keychain (`kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`) and passed to `oneclick-hotspot-helper` strictly over the authenticated root-owned helper IPC socket (or stdin pipe when invoked directly as root)—never argv, env, or temp files.
- **Redacted support bundles & count-only alerts:** Diagnostic bundles redact passwords, network names, MACs, IPv4, and IPv6 addresses. New-device notifications report counts only.

## CLI Parity

```bash
OneClickHotspotApp --status    # Prints: state=<on|off|starting|stopping|error|unknown> clients=<n> max=<m>
OneClickHotspotApp --on        # Start hotspot (exits 4 if uplink is metered / Low Data Mode)
OneClickHotspotApp --off       # Stop hotspot
OneClickHotspotApp --toggle    # Toggle hotspot
OneClickHotspotApp --menubar   # Start in menu bar only (alias: --tray)
OneClickHotspotApp --diagnose  # Run macOS diagnostics and print results
OneClickHotspotApp --version   # Print version (1.3.8)
OneClickHotspotApp --help      # Print usage
```

Exit codes match Windows One Click Hotspot:
- `0`: OK / hotspot on
- `1`: General error
- `2`: Invalid CLI arguments
- `3`: Hotspot off (`--status`)
- `4`: Metered / Low Data Mode confirmation required in app window
- `5`: Hotspot busy or controlled by an elevated instance
- `6`: Command failed

## Building & Testing on macOS

Prerequisites: macOS 13+, Xcode 15+ (Swift 5.9+), and Rust toolchain (`cargo`).

### Run Unit Tests
```bash
cargo rustc --manifest-path native/Cargo.toml --release --lib --crate-type staticlib
HOTSPOT_CORE_LIB_DIR="$(pwd)/native/target/release" swift test --package-path macos
```

### Build `.app` Bundle & Release ZIP
```bash
chmod +x macos/scripts/build-app.sh
./macos/scripts/build-app.sh
```

Artifacts are written to `macos/dist/`:
- `One Click Hotspot.app` (with `Contents/MacOS/OneClickHotspotApp`, `Contents/Helpers/oneclick-hotspot-helper`, and `Contents/Library/LaunchDaemons/io.github.slowcooker648.oneclickhotspot.helper.plist`)
- `OneClickHotspot-macos.zip`
- `SHA256SUMS-macos.txt`

## Removal / Uninstall
1. Turn off the hotspot and quit **One Click Hotspot** (and disable **Launch at Login** if enabled).
2. Move `One Click Hotspot.app` to Trash.
3. Optionally remove local logs, preferences, IPC socket, and Keychain entry:
   ```bash
   rm -rf "$HOME/Library/Application Support/OneClickHotspot"
   rm -rf "$HOME/Library/Logs/OneClickHotspot"
   defaults delete io.github.slowcooker648.OneClickHotspot || true
   security delete-generic-password -s io.github.slowcooker648.OneClickHotspot || true
   ```
