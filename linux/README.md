# One Click Hotspot for Linux (v1.3.8)

Native Linux port of One Click Hotspot powered by NetworkManager, the shared `hotspot-core` Rust crate (zero external crates beyond `hotspot-core` + `std`), and a native C11 GTK4 + libadwaita desktop window.

## Requirements

- Linux with **NetworkManager** (`nmcli`) and **dnsmasq-base** (`dnsmasq`)
- **iw** and **iproute2** (`ip`) for AP capability, station, neighbor, and route inspection
- Optional runtime helpers:
  - **pkexec** (Polkit) for one-click Diagnose repairs
  - **wl-clipboard** (Wayland) or **xclip** / **xsel** (X11) for CLI clipboard copy with 60 s auto-clear
  - **libnotify-bin** (`notify-send`) for count-only new-device alerts
- Build dependencies for the GTK4 GUI (Ubuntu 24.04 / Debian / Fedora):
  - `libgtk-4-dev`, `libadwaita-1-dev`, `pkg-config`, and a C11 compiler (`gcc` or `clang`)

## Building from Source

### 1. Build the CLI & background daemon (`oneclick-hotspot`)

```sh
cd linux
cargo build --locked --release
```

The binary is written to `linux/target/release/oneclick-hotspot`.

### 2. Build the native GTK4 + libadwaita GUI (`oneclick-hotspot-gui`)

```sh
cd linux/gui
make
```

`Makefile` automatically builds `../../native/target/release/libhotspot_core.a` (`--crate-type staticlib`) if `HOTSPOT_CORE_A` is not provided, then compiles `main.c` with `-std=c11 -Wall -Wextra -Werror`.

## CLI Usage & Exit Codes

```text
oneclick-hotspot [--status | --on | --off | --toggle | --tray | --diagnose | --qr | --json | --admin VERB... | --version | --help]
```

| Exit Code | Meaning |
| --- | --- |
| `0` | Success (or hotspot is `on` for `--status`) |
| `1` | General error / unknown or transitioning status |
| `2` | Invalid arguments |
| `3` | Hotspot is `off` (for `--status`) |
| `4` | Metered connection requires interactive confirmation |
| `5` | Busy or controlled by an elevated instance |
| `6` | Start/stop/toggle command failed |

`--status` prints the exact Windows-parity machine-readable line:

```text
state=<on|off|starting|stopping|error|unknown> clients=<n> max=<m>
```

## Security & Privacy Model

- **No secrets in process argv or shell history**: Wi-Fi passphrases are never passed on `nmcli` command lines (avoiding `/proc/<pid>/cmdline` leaks) and `NMCLI_HISTORY_FILE=/dev/null` is enforced.
- **Zero-trust local IPC**: The background daemon binds an owner-only Unix domain socket at `$XDG_RUNTIME_DIR/oneclick-hotspot.sock` (`0700` dir / `0600` socket), verifies `SO_PEERCRED` peer UID on every connection, and refuses to listen when running as `root` (`geteuid() == 0`).
- **Strict Polkit repair allowlist**: `--admin` accepts only 1..=16 unique allowlisted verbs (`enable-nm`, `unblock-wifi`, `disable-wifi-powersave`, `allow-hotspot-firewall`) and exits `-1` before running anything if invalid or non-root.
- **No passwords on disk**: `$XDG_CONFIG_HOME/oneclick-hotspot/config.ini` (`0600`) stores preferences only; credentials remain in NetworkManager.
- **Auto-hiding secrets & redacted support bundles**: Revealed passwords and QR codes auto-hide after 30 seconds or focus loss; copied passwords auto-clear after 60 seconds if unchanged; exported support ZIPs redact passphrases, network names, MAC, IPv4, and IPv6 addresses via `hotspot_core::redact_support_text_with_names`.

## Non-Root User Installation

Place `oneclick-hotspot`, `oneclick-hotspot-gui`, `SHA256SUMS-linux.txt`, and `packaging/` in a release directory and run (as your normal user):

```sh
sh install.sh
```

### Optional Polkit One-Click Repairs

To enable privileged one-click Diagnose repairs via `pkexec`, `oneclick-hotspot` must be installed root-owned and non-writable (refusing to elevate user-writable binaries) alongside the Polkit policy file. The policy uses `auth_admin_keep`, which prompts for administrator authentication and caches authorization briefly per Polkit policy:

```sh
sudo install -o root -g root -m 0755 "$XDG_BIN_HOME/oneclick-hotspot" /usr/local/bin/oneclick-hotspot
sudo install -o root -g root -m 0644 packaging/io.github.slowcooker648.oneclickhotspot.policy /usr/share/polkit-1/actions/
```
