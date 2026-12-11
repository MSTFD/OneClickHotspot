# Freeware implementation notes

## Public release scan

The release was prepared from the freeware working tree. All 22 commits reachable
from the three local branches were inventoried. The scan covered 142 distinct file
blobs, commit metadata, the working files and the untracked vendor directory.
Checks looked for credential formats and assignments, private keys, email addresses,
personal paths, hostnames, binary packages and network endpoints. The old server
contains a test-only signing key and a signed test vector. No live credential was
identified. Upstream copyright contacts are retained verbatim. Legacy co-author
trailers, the old server, paid-product documents and packaging stay in local history.

Only the project-drawn application icon is a binary source asset. The vendor driver
and cabinet, catalog, toolchains, test artifacts and executable are excluded from
the public tree. Cargo.lock matches the notices for qrcodegen 1.8.0, windows-sys
0.61.2 and windows-link 0.2.1. The standard library notice is from Rust 1.100.1.
The existing upstream license texts were retained.

The review covered support ZIP generation, native extraction and loading, repair
operation validation, the UAC launch path, the quoted startup command and logging.
The release omits free-form status, repair and exception details from logs,
strips the local PDB path and remaps Rust source paths. Elevated native operations
use a protected Program Files cache. The user-visible errors still appear in the UI.
The reviewed UI edits include password masking and layout fixes. Older exported
bundles and logs already on disk are unaffected. Review a bundle before sharing it.

The pre-publication test command passed seven Rust tests and 173 C# tests. The
x86, x64 and ARM64 native targets built. ARM64 hardware testing is outstanding.
Earlier dated measurements below describe development builds.

The current app is a portable, unsigned EXE. All features are free. The former
commercial plan is superseded: there is no paid tier, licence server, account,
telemetry, signing step, MSIX installer or automatic updater.

## Runtime and integration

- WinForms on .NET Framework 4.8, built as AnyCPU with the .NET SDK.
- Version 1.1.0 embeds a Rust core for x86, x64 and ARM64. Typed Windows API calls
  replace adapter/service WMI scans and hand-parsed network structures. QR encoding
  and pixel generation, DNS probing, validation and source selection run in Rust.
  WinForms and WinRT hotspot control remain in C#.
- Each architecture's DLL is compressed inside the EXE, extracted to a
  hash-named cache, verified while locked, and loaded through the locked handle's
  final path, so a junction can't swap it before loading. A copy that fails the check
  is extracted again once; if loading still fails, the app reports the error
  and exits. The CRT is statically linked; dependencies resolve only from the Windows
  system directory.
- Diagnostics, periodic health reads and reads of the saved network and connections
  run off the UI thread, and the newest read wins. Polls do not overlap; a newer user
  operation invalidates a pending snapshot. Empty client lists avoid neighbor scans.
  Saved settings refresh every 30 seconds while visible, on activation and after
  saves, instead of every three seconds even in the tray.
- Windows mobile-hotspot access through `NetworkOperatorTetheringManager`.
- Ordinary use runs as the signed-in user. Only requested service and adapter fixes
  relaunch the EXE through Windows' administrator prompt.
- Optional startup uses this user's registry Run entry with a quoted EXE path and
  `--tray`. Moving the EXE requires enabling startup again from the new location.
- Settings and logs are local. Exported support bundles redact network credentials
  and device addresses. There is no automatic upload.
- Repairs and hotspot configuration remain in Windows when the EXE is deleted.
  There are no uninstall restoration tasks.

## Verification on 2026-12-10

All 172 C# tests pass, with the three Windows integration checks and native query
measurement explicitly enabled for the final run. Seven Rust tests and Clippy with
warnings denied pass. Twelve native integration/regression tests also pass in a
32-bit process. All three native release targets build. OpenCV decoded all six
sample QR images to their exact original payloads, including Unicode, delimiter
escaping and maximum credential lengths. The final EXE is 599,040 bytes.

Matched standalone .NET Framework benchmarks on this PC used the same STA harness
against 1.0.1 and 1.1.0, one warmup and six measured calls each:

| Operation | 1.0.1 mean | 1.1.0 mean |
|---|---:|---:|
| Wi-Fi adapter/driver query | 854.884 ms | 1.241 ms |
| ipnat service query | 19.104 ms | 0.366 ms |
| Source enumeration | 71.728 ms | 50.713 ms |
| Client enumeration, no connected clients | 20.978 ms | 7.281 ms |
| Saved hotspot settings (unchanged WinRT API) | 40.588 ms | 41.042 ms |

These measure warmed query latency on one PC, not hotspot connection speed. The
initial Rust extraction/load is excluded. WinRT settings reads are essentially
unchanged; reducing their frequency is the optimization.

On this Windows 11 x64 PC, running without elevation:

- The Realtek 8851BE adapter reports no device error.
- The hotspot is on, sharing Ethernet, with the sharing services running and the
  hotspot gateway answering DNS queries.
- Start-at-sign-in registration, disabling, re-enabling and removal pass. The test
  leaves startup disabled as it was before the check.
- The portable EXE launches without a companion configuration file.
- Version 1.0.1 replaces fixed positions with resizable layouts. Settings and QR
  stack when narrow, long text wraps, short main windows scroll, device columns fit
  their list, and diagnostic results and actions reflow on resize. Layout checks
  simulate 100%, 125%, 150% and 200% scaling. Control-rendered images were inspected;
  live desktop capture was unavailable because the automation helper could not
  connect in this session.
- No phone is currently connected, so phone internet access is not established by
  this check. Startup is off; Windows' Settings-page rendering cannot be checked by
  the diagnostics API.

Windows 10, ARM64, other Wi-Fi chipsets, actual sign-out/sign-in, suspend/resume and
physical phone connectivity still need the manual matrix in TEST-PLAN.md.

## Interface refresh on 2026-12-10

The windows use Windows 11's type ramp (Segoe UI Variable, or Segoe UI on Windows
10), a 4 px spacing grid, a status banner, an accent toggle, status icons and a
quieter tray menu. Fonts are shared instead of made per window, the device and
result lists are double-buffered, and unchanged polls cause no layout or repaint.
All 175 C# tests pass. Over 30 Diagnose open/close cycles, GDI and USER handle
counts stayed constant.

Medians of seven alternating runs on this PC, from process start, with the window
shown and no hotspot change:

| Measure | Before | After |
|---|---:|---:|
| First paint and idle | 537 ms | 313 ms |
| Saved network and connections shown | 538 ms | 407 ms |
| Working set after 4 s | 59.9 MB | 61.0 MB |
| Private bytes after 4 s | 34.0 MB | 35.0 MB |
