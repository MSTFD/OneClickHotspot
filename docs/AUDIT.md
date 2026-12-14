# Freeware implementation notes

## Version 1.3.9

Republishes the 1.3.8 code with the later Linux, macOS and README changes. The
repository history was rewritten to remove a personal email address from commit
metadata, so the 1.3.7 and 1.3.8 releases, which pointed at the old commits, were
withdrawn.

## Version 1.3.8 review

- **Support export, redaction and bundle compression (`Support`):** replaces per-line
  `StreamReader.ReadLine()`, `DateTime.TryParseExact()`, and `String.Split()` filtering in
  `ExportEvents` with a UTF-8 `ByteSlice` scanner and allocation-free timestamp/diagnose parsing
  (keeping BOM and non-ASCII parity; `-59.5%` calling-thread allocations on a 512 KiB log).
  Deduplicates network names across `Redact` and `WriteBundle`, skips non-present names, hoists
  constant MAC/IPv4/IPv6 `Regex` instances, and switches `WriteBundle` ZIP entries to
  `CompressionLevel.Fastest` with a 32 KiB notices buffer (`-53.7%` full export and `-31.7%` empty
  export allocations) while keeping full redaction and `MOVEFILE_WRITE_THROUGH` intact.
- **Native Windows scan fast paths (`native/src/windows.rs`, `WindowsPlatform`):** replaces runtime
  `wide(...)` allocations for fixed registry/service names with compile-time UTF-16 slices,
  compares adapters via binary `GuidKey`/`parse_guid_key`, filters `SetupDi` properties by active
  interface GUIDs, short-circuits integer tunnel types and prunes non-matching Wi-Fi devices early,
  reuses a single lowercase scratch buffer in `classify_adapter_with_buf`, and short-circuits empty
  VPN route scans plus caches `GetIpInterfaceEntry` metrics in `oh_vpn_routes` (preserving ABI 4).
  Reuses `AdapterMetadataCache` in `WindowsPlatform.Interfaces`, formats GUID keys once in
  `Descriptions()`, and caches `WindowsPlatform.IsAdmin()` in a `Lazy<bool>`.
- **DPI layout batching and paint churn (`DpiForm`, `HotspotForm`, `DiagnoseForm`, `Artwork`):**
  adds nested `LayoutBatch.Tree` and `DpiForm.IsScalingDpi` batching on `HotspotForm` (`-40.0%` DPI
  scaling allocations and ~`20%` faster DPI transitions), keeps targeted `PauseDpiLayout` on
  `DiagnoseForm` (`393,736 B`) while batching `Theme.Apply(list)` inside `DiagnoseForm.Run`
  (`-15.9%` dialog open allocations), caches `DetectVariableFont()`, caches the pixel-sized
  `Artwork.Glyph` font (cleared in `Theme.Reset()`), and reuses `ChoiceBox`'s chevron array.
- **Native cache repair hardening (`NativeCore.ExtractCore`):** guards `.tmp` cleanup in `finally`
  against transient scanner locks and retries via `FileNotFoundException` if a damaged
  `hotspot_core.dll` vanishes mid-repair, while still failing fast on reparse points.
- **Repository reroute (`README.md`, `tests/InstallerTests.ps1`):** updates repository, release,
  installer, and provenance attestation links to `slowcooker648/OneClickHotspot` after the
  GitHub account rename.

## Version 1.3.7 review

- **Layout batching and DPI resilience (`HotspotForm`, `DiagnoseForm`, `DpiForm`):** batches nested
  WinForms layout during construction, rendering, theming and monitor changes, restores fonts if a
  DPI transition is interrupted, updates device `ListView` rows in place, and coalesces resize
  column sizing. Scripted desktop session time dropped ~46% (`957 ms` → `517 ms`), main DPI scaling
  ~73% (`576 ms` → `158 ms`), diagnostics DPI ~79% (`174 ms` → `36 ms`), and 8-device rename ~94%
  (`1.47 ms` → `0.09 ms`).
- **Windows queries and bounded reads (`WindowsPlatform`, `Diagnostics`, `HotspotController`):**
  reads each WinRT profile adapter once per scan, limits diagnostic capability probes to the active
  band/security and 2.4 GHz check, caps stalled background Windows reads (`8` slots) while reserving
  one dedicated bounded read for expired auto-off, and backs off persistent idle `Unknown` polling
  to 15 s (253 vs 1,200 reads/hour, keeping fast polling when `last == On`, watching clients, or
  running timers). Real Windows diagnostics dropped ~27–31% (`206–210 ms` → `143–153 ms`),
  `Sources` ~27% (`67.5 ms` → `48.9 ms`), and `InternetSourceId` ~34% (`6.6 ms` → `4.4 ms`).
- **Support exports, buffers and native cache (`Support`, `NativeCore`, `WindowsPlatform`):**
  prefilters address redaction without changing outputs (12,500-case parity), reads a bounded shared
  log snapshot dropping incomplete trailing lines, and checks cancellation between queries (full
  export `261 ms` → `35–41 ms`, `-84–87%`). Sizes `hosts.ics` buffers to the open file (`528 KB` →
  `4.9 KB`, `-99%`). Streams verified Rust core extraction with per-digest mutex serialization and a
  bounded 1.27 s repair retry window (`409 KB` → `52 KB`, `-87%`). Uses a scrubbed unmanaged buffer
  for `RenderWifiQr` (`166.8 KB` LOH → `184 B`, `-99.9%` managed allocation), initializes the Rust
  output buffer with `ptr::write_bytes`, and moves test-only two-step QR wrappers into tests.
- **Command pipe under worker pressure (`LocalCommandPipe`):** arms the initial overlapped accept
  immediately, shares bounded I/O timeout helpers, and discards queued commands if the caller
  disconnects before execution.

## Version 1.3.6 review

- **Fail-closed logging (`WindowsPlatform.LogFolder`, `Support.Append`, `Support.ReadLog`,
  `DiagnoseForm.ViewLog`):** the log folder is `null` unless its root is a local drive
  (`LocalPath.IsLocalRoot`), and an elevated copy never falls back to `%LOCALAPPDATA%`.
  Logging no longer touches `NativeCore`, so it can't load the native library.
- **Elevated helper (`Admin.ValidBatch`, `Admin.Execute`, `WindowsPlatform.AdminArguments`):** a
  command line is checked whole before anything runs: 1 to 30 allowlisted verbs, no repeats.
  Otherwise `Execute` returns -1 with no Windows call. The helper writes no log.
- **Clipboard (`PrivateClipboard.Copy`, `WindowsClipboard.Set`, `SecretTextBox`):** the password
  is encoded once into a buffer that's wiped afterwards. Global memory that wasn't handed to the
  clipboard is zeroed before it's freed. The password box sends its own copy through the private
  clipboard and ignores cut. Sleep and a saved new password clear a copied password, and sleep
  also hides the password and QR code.
- **Stale settings (`HotspotForm.ReadNetwork`):** a failed read hides the secrets and, unless the
  user is editing, drops the saved network so QR and Copy stay off until a fresh read succeeds.
- **Device names (`WindowsPlatform.Clients`):** names from the hotspot and `hosts.ics` pass
  through `ClientSanitizer.SanitizeDisplayName`.
- **Command line and IPC (`HotspotForm.Main`, `HotspotForm.RunCommand`,
  `HotspotController.RunHeadlessCommand`):** `CliCommand.Parse` decides the path. `--status` reads
  only the tether state, with no mutex, native library or window. `--on`, `--off` and `--toggle`
  go to the running copy over `LocalCommandPipe`, or run once without a window, with no questions
  and no internet wait. Only a start loads the native library. The single-instance mutex
  (`UserMutex`) is owned by the current user, and a second launch no longer calls
  `AllowSetForegroundWindow(-1)`. Only an unelevated tray instance listens on the pipe, and a
  failed listener doesn't stop startup.
- **Password rotation (`HotspotForm.GeneratePassword`):** **Generate** fills in a
  `PasswordGenerator` password without saving it, showing it, or changing the band or security.
  Saving a changed password while devices are connected asks first.
- **Auto-off (`HotspotController.AutoOffMinutes`, `SetAutoOffMinutes`, `AdvanceAutoOff`):** the
  `autoOff` setting is allowlisted to 30, 60, 120 or 240 minutes. The countdown takes the larger
  forward step of the monotonic and wall clocks, so neither sleep nor a clock set back extends
  it. It survives restarts to switch connections, save settings or repair, and is cleared by
  Turn off, by a terminal failure and by an external stop. A wake after the time ran out cancels
  recovery, and the next poll stops a radio that's still on. Polls are fast in the last 20 s.
- **Tray and notifications (`TrayTooltip.Format`, `HotspotForm.ShowBalloon`,
  `NotificationGate.BalloonLimiter`):** the tray tip holds no network name or password. All
  balloons go through one gate that respects Windows' notification state, with a 10 s cooldown
  for anything but errors. **Copy password** in the tray copies the saved password, or one read
  for that copy only, without showing the window.
- **New-device alert (`HotspotController.WatchClients`, `ClientsComplete`,
  `HotspotForm.WatchJoins`):** opt-in. It compares MAC addresses held in memory for the session,
  but only after a complete device list. The first list after enabling, after turning on or after
  a wake is the silent baseline, and several joins make one alert with a count only.
- **Window size:** the client area is 808 x 824 at 96 DPI (with compact card padding and
  the self-explanatory auto-off label without a separate helper note, leaving comfortable headroom
  above 812 px content height at 100% and 125% text scales). `MinimumSize` stays 460 x 380.

## Version 1.3.5 review

- **Per-Monitor DPI v2 (`src/app.manifest`, `src/Layout.cs`, `src/Hotspot.cs`):** Upgraded the
  manifest to `true/pm` and `PerMonitorV2, PerMonitor, System`, and added `DpiForm`, `FontSet`,
  and `HeadingLabel` so `HotspotForm`, `DiagnoseForm`, and `RepairDialog` rescale cleanly on
  secondary-monitor launch and `WM_DPICHANGED` moves without requiring an external `.exe.config`
  file. `DpiForm.ApplyDpi` remaps all descendant fonts before disposing prior non-shared font
  sets, resets `MinimumSize` and `content.MinimumSize` before scaling down, re-renders visible QR
  codes at the target DPI, and rescales tray icon bitmaps and `RepairButton` UAC shield margins.
- **Epoch- & TTL-cached adapter metadata (`AdapterMetadataCache` in `src/Hotspot.cs`):**
  `WindowsPlatform.Sources(bool diagnostic)` and `InternetSource()` reuse cached
  `NativeCore.AdapterKinds()` and NIC descriptions within the same `NetworkStatusChanged` epoch and
  a 60 s TTL while always bypassing the cache when `diagnostic == true` (`Diagnose`) and rejecting
  both cross-epoch and same-epoch stale overwrites via monotonic version guards.
- **Compact native core & safe cache pruning (`native/`, `src/NativeCore.cs`):** Switched Rust
  release builds to `opt-level = "z"` and `lto = "fat"` (preserving unwinding and static CRT),
  replaced the last runtime `format!` allocations in `native/src/windows.rs` with fixed ASCII
  buffers (`guid_text`, `format_driver_date`), and added `NativeCore.PruneOldCaches` (invoked
  only on the single-instance GUI startup path via `PruneUnusedCaches()` with a 10-minute age
  grace window, strict 64-hex naming checks, reparse-point skips, and locked-file tolerance).
- **CI & supply-chain hardening:** Upgraded `actions/download-artifact` to `v8.0.2` (Node 24
  clean), added `global.json`, enabled NuGet `packages.lock.json` locked restores in CI, and added
  a two-build byte determinism check in `.github/workflows/release.yml` using Windows PowerShell
  for consistent `native/build.ps1` gzip packaging.

## Version 1.3.4 review

- Native core bumped to **ABI 4**: `oh_adapter_kinds` classifies adapters into Physical, Tethered,
  Hyper-V External Switch, Local Virtual Switch (`vEthernet (WSL)`/`Default Switch`), VPN tunnel, and
  Wi-Fi Direct Virtual (`vwifimp`); `oh_vpn_routes` checks default and split-default (`0.0.0.0/1` +
  `128.0.0.0/1`) plus subnet-overlapping VPN routes; `oh_dns_probe` returns tri-state
  `Blocked`/`Answered`/`UpstreamError` with fixed stack query and sinkhole fallback;
  `oh_wlan_frequency` passes the active SSID/BSS type for hidden networks, falls back to
  `wlan_intf_opcode_channel_number` + PHY type, and distinguishes `ERROR_ACCESS_DENIED (-5)`;
  `oh_virtual_wifi_adapter` checks `vwifimp` health; `oh_neighbors` uses `GetIpNetTable2` ranked by ICS
  subnet and reachability state; and native Win32 exports (`oh_service_set_start`, `oh_service_stop`,
  `oh_device_change`) retire `sc.exe` and `pnputil.exe` from elevated repairs.
- `native/build.ps1` adds `-C link-arg=/Brepro`, version-sorted SDK/MSVC discovery (avoiding WDK
  `wdf` sort breakage), host-matched ARM64 linker/tests, `-UsePrebuilt <dir>` for two-stage DLL
  signing, and emits `native.manifest` so `NativeCore.Load` skips embedded archive decompression and
  allocation on verified cache hits.
- Backend reliability, security & performance: plain-verb `--admin` arguments remove base64 and
  device IDs from elevated command lines; `Main` enables `SetDefaultDllDirectories(0x800)`;
  elevated UI runs log under `ProgramFiles\OneClickHotspot` and open logs directly in `notepad.exe`;
  Smart App Control / App Control (`4551`/`1260`) and `ProcessArchitecture` are reported cleanly;
  `RegisterSuspendResumeNotification` and `RegisterPowerSettingNotification` track suspend,
  resume and console display events. A gap longer than 30 seconds between polls with the
  display off also triggers wake recovery for Modern Standby. `Diagnostics` adds VPN-route, `hosts.ics`, DFS
  channel, Hyper-V/WSL switch, `FirewallProduct` active-state, Windows Firewall `BlockAllInboundTraffic`,
  direct CIM power (`0x18`), multi-radio Wi-Fi, and boot-bounded `NatUnloadFailed()` checks.
  Connection and access-point reads use `ReadAsync`, `Activated`/`Initialize` consolidate visible refreshes, and
  hidden steady timer interval switches to 15 s.
- UX, accessibility & privacy: focus is preserved across disabling controls (Save, Keep, Diagnose),
  Diagnose updates `summaryState` for export/log/restart messages, Save reads **Save and restart**
  while active, the window uses `SetWindowDisplayAffinity` while secrets are visible, **Copy** writes
  passwords with clipboard-history/cloud-sync/monitor exclusions and 60 s sequence-checked auto-clear,
  fonts scale with Windows `TextScaleFactor` up to 225%, High Contrast adds borders and highlight focus,
  connected devices keep MAC selection across updates with `Ctrl+C`/menu copy and content-sized
  columns, and inline validation blocks invalid credential edits while allowing connection-only changes.
- Release & installer: GitHub Immutable Releases and `v*` tag ruleset enabled; `.github/workflows/release.yml`
  adds minimal permissions, two-stage SignPath DLL signing, early tag/version validation, toolchain logging,
  and `actions/attest-build-provenance`; `README.md` installer refuses elevated sessions, narrows process
  checks, conditionally enables TLS 1.2 while preserving `SystemDefault`, handles 403/429 rate limits and
  missing digests distinctly, and keeps `temp` cleanup from masking errors.

## Version 1.3.3 review

- `WindowsPlatform.IcsGateway()` (`NormalizeGateway`) and `NativeCore.IcsDhcp` enforce
  strict 4-octet dotted-quad IPv4 validation, falling back to `192.168.137.1` / `false`
  when `ScopeAddress` is whitespace, malformed, shorthand, or non-IPv4.
- `Admin.Run`, `Admin.Batch`, `Admin.Failure`, and `Admin.Execute` reject null, empty,
  blank, or oversized (`> 30`) operation lists so failed/empty helper calls are never
  reported as success.
- `Support.Redact` applies `\w` word-boundary assertions only on edges that are themselves
  word characters, hiding symbol-edged SSIDs (such as `@Cafe` or `Wifi!`) even adjacent
  to word characters.
- `NativeCore.Load` checks `LocalFinalPath` on `GetFinalPathNameByHandle` output so mapped
  network drives resolving to `\\?\UNC\...` cannot load the native DLL.
- `Main` handles `UnauthorizedAccessException` when creating `Local\OneClickHotspot` (for
  example, when an elevated instance owns the mutex) and wakes the running window cleanly.
- The PowerShell setup block in `README.md` stages and SHA-256 verifies all four files
  before replacing any existing target, records `.bak` backups before `[IO.File]::Replace`,
  preserves unrecoverable `.bak` files with a warning, and isolates per-file rollback
  deletes/restores while rethrowing the original failure.
- `HotspotForm.Rethemed` marshals and coalesces theme updates onto the UI thread; `Woke`
  and `Crashed` guard handle creation and disposal; `Theme.Mark` locks font creation and
  `Theme.Reset()` releases it on disposal; `HotspotForm.Dispose` closes any open
  `DiagnoseForm`; `ViewLog` catches file-launch exceptions; and `RenderQr` guards empty
  credentials, non-positive sizes, and caps pixels at `4096`.
- `Wait.Within` defers `CancellationTokenSource` disposal on timeout until the abandoned
  WinRT task settles (still observing faults), `WindowsPlatform.Manager` verifies a
  `managerEpoch` around profile creation after `Watch()`, and `Support.WriteBundle` /
  `DiagnoseForm.ExportTo` honor cancellation so timed-out exports do not commit late.
- Rust core (`native/src/lib.rs`, `native/src/windows.rs`) adds `ERROR_INSUFFICIENT_BUFFER`
  verification and retry loops in `oh_service` (plus `NativeCore.Service` null/empty guard),
  RAII `Drop` sentinel/null guards, per-device `continue` resilience in `oh_wifi_adapter`,
  surrogate-safe `copy_text`, `error == 0` / `ERROR_NO_DATA` / retry-slack handling in
  `ip_table` (`oh_ics_dhcp`, `oh_neighbors`), pointer alignment guards, `StrictUtf8` in
  `NativeCore`, `2.4–7.2 GHz` bounds in `oh_band_of`, case-insensitive DNS QNAME echo,
  and full `ANCOUNT` answer-record and compression-pointer validation in `dns_reply_matches`.

## Version 1.3.2 review

- Enabling **Start at sign-in** verifies the EXE against its launch-time SHA-256
  digest before writing `HKCU\...\Run` as `REG_SZ`, preserves literal percent
  sequences (`DoNotExpandEnvironmentNames`), and clears `StartupApproved` only
  after a successful write. Disabling startup remains available even without a
  verified baseline.
- Network name validation rejects whitespace-only names, control characters,
  line/paragraph separators, BOM, Unicode bidirectional formatting controls and
  unpaired UTF-16 surrogates before Windows or Diagnostics accepts them.
- The UI renders QR codes directly through `oh_wifi_qr_render` (native ABI 3)
  without creating an intermediate managed `WIFI:` payload string. Rust scrubs
  its temporary payload bytes on drop, and the managed host clears temporary
  UTF-8 and pixel buffers in `finally` blocks.
- Support bundle exports run asynchronously off the UI thread, write to a
  sibling temporary file, refuse redirected symlink targets, commit atomically
  via `MoveFileEx`, and remove the temp file on failure so an existing good file
  is never truncated or overwritten.
- Duplicate Windows connection queries are avoided across Diagnostics, routine
  polls, single-connection source selection, timer refreshes and profile lookup.

## Version 1.3.1 review

- The QR code contains a reusable password. The app draws it on request, limits
  both reveals to a shared 30-second window and discards the image on hide.
- For administrator repairs, the app compares the EXE with its launch-time
  SHA-256 digest and holds a read handle that denies writes and deletion during
  relaunch. If it cannot verify the file, the repair stops before the UAC prompt.
  This checks for changes since launch. It cannot establish who published the EXE.
- Older logs can contain names or credentials that Windows no longer supplies.
  Support ZIPs keep only recognized events and replace startup details with a
  fixed message. The local logs are left intact for local troubleshooting.
- The optional PowerShell setup checks GitHub's digests for all four files,
  checks the three payloads against the manifest and verifies each staged copy
  before replacing its destination. Both sources of hashes rely on GitHub
  release integrity. The portable EXE remains unsigned.
- Completed Windows calls avoid or cancel unused timeout timers. A timeout
  still requests cancellation. A driver call that ignores it can continue.

## Version 1.3.0 review

Tests with synthetic credentials reproduced several ways an old or canceled
decision could affect a later operation. A metered connection now requires an
explicit saved approval and an identified network. Canceling a prompt or changing
profiles during it discards the pending approval. A failed settings verification
after shutdown leaves the hotspot off. A band repair also checks for changes
made in Windows during the stop.

Support exports omit logs and detailed results when the current credentials
cannot be read. The log reader skips oversized and redirected files. Redaction
also covers dotted MAC addresses. The repair helper rejects control characters
and quotes in device identifiers. The loader checks the local cache root and
rejects redirected cache entries before loading a hash-verified DLL.

Release actions are pinned to the commits used for the 1.2.1 build. Signing
remains optional and the release is unsigned. Testing does not certify that all
security defects are absent. No live adapter reset, elevated repair or PC restart
was needed for this review.

## Version 1.2.1 phone visibility and address diagnostics

On a Realtek 8851BE, Windows reported an active hotspot on Auto while the phone
could not see it. Starting on 2.4 GHz over Ethernet with the same credentials
and WPA2 restored visibility, association and internet access on the phone.
The actual channel selected by Auto was unavailable. The app offers this band
change explicitly because it cannot measure visibility from the phone.

HomeNet reported neither sharing role and the private interface appeared as a
second hardware Wi-Fi adapter. The original check flagged the hotspot's own
address. The fallback checks the running SharedAccess process's exact DHCP
binding, a unique manual /24 gateway on Wi-Fi with no upstream IPv4 gateway,
and an active hotspot. Tests cover overlapping VPN and secondary addresses.
The live check passed with one connected device and a successful DNS response.
No router, driver, firewall or location permission changes were needed.

## Version 1.2.0 release checks

The release review covered credential handling, diagnostic exports, native library
loading, startup, elevated repairs and release permissions. A failed final check
now cancels any pending PC restart. Each retry checks the selected network and
its cost again, including when the adapter stays the same. Support exports omit
the log if Windows cannot supply the current hotspot credentials for redaction.
The native loader rejects a relative cache path. Elevated batches are bounded.

The build job has read access. Only the tag publication job can write a release,
and it checks that the tag matches the EXE version. The optional signing step
remains disabled for this unsigned release. The original vendor files, old
commercial history and local test output remain outside the public source tree.
ARM64 was cross-compiled and still needs hardware testing.

## Original 1.1.0 public release scan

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
telemetry, MSIX installer or automatic updater.

## Internet sharing driver on 2026-12-11

Error 31 on ipnat alone no longer counts as a stuck driver. On this PC, a Realtek
driver reset left ipnat stopped with error 31, and the next hotspot start loaded it
normally. The real wedge on 2026-12-04 also logged Kernel-PnP event 1080 ("\Driver\IPNAT
failed to unload", 0xC0000034) 1,212 times. Windows writes that event to the
Microsoft-Windows-Kernel-PnP/Device Management log, not System, with the driver in the
FailureName field. Signed-in users can read that log.

The app treats the driver as stuck until restart when ipnat isn't running and there is
an unload failure since boot, or when the repair's elevated start leaves it stopped with
error 31. Then Diagnose offers only Restart the PC, and the poller stops turning the
hotspot back on. A stopped driver with error 31 gets the driver restart only after a
refused start or a drop. The event query is bounded by the tick count and runs only while
ipnat isn't running. On this PC it took 11.6 ms warm and 15 ms cold, and found nothing
since boot. The elevated helper's allowlist is unchanged. Seven Rust tests and 204 C#
tests pass.

## Backend audit fixes on 2026-12-11

All 20 findings of the backend audit were addressed, plus one more: Fix all no longer
opens Settings pages just before the PC restarts. Hotspot changes run one at a time,
and Turn on or Turn off during one decides the end state. Windows calls that time out
are canceled, and a start Windows completes late is kept or turned off. The hotspot
is managed through the connected profile, follows the shared connection on network
changes and every 30 seconds, and re-picks it on each start attempt. Metered consent
is kept per network and asked for unknown costs. An unknown hotspot state shows as
Checking and isn't counted as a drop. Settings are written only once the hotspot is
off and read back. Diagnose reports what the running hotspot shares, checks addresses
against the hotspot's range and every interface that's up, reads adapter power saving
from the driver, and refuses 6 GHz without WPA3. The Wi-Fi adapter is picked by its
driver's interface type, medium and characteristics, a working one first. A WPA3-only
QR code says SAE (native ABI 2). The support bundle also hides the names read when
Diagnose ran. Turning Wi-Fi on counts only once Windows reports it on.

The elevated helper's allowlist is unchanged; no new operation runs elevated. Read-only
checks on this PC, unelevated, with the hotspot off: the tethering manager for the
internet profile and for the Wi-Fi adapter's profile both said Off, 0 of 8 devices;
the HomeNet sharing query returned 11 rows in about 25 to 150 ms and no shared
connection; the native adapter query found the Realtek adapter (interface type 71,
no problem code); the driver power query failed with "Generic failure", so the
registry value (set) is shown as Can't check; two interfaces were up and neither used
192.168.137.x. Eight Rust tests and 271 C# tests pass.

Still needs real hardware: whether HomeNet names the shared connection while Mobile
Hotspot runs, iPhone handling of SAE join codes, the driver power query on other
chipsets, a start Windows completes late, network-change bursts as the hotspot
starts, 6 GHz adapters, and machines with more than one Wi-Fi adapter.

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
