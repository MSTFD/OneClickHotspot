# Test plan

## Performance checks

Use the same Windows machine, power mode, display settings, SDK and Rust toolchain
for both revisions. Start from a clean Release build. From Windows PowerShell, run

    .\benchmarks\Measure.ps1 -Samples 11
    .\benchmarks\Measure.ps1 -Windows -Samples 31

The first command uses scripted Windows data, hidden forms, temporary files and the
real QR encoder. The second reads this PC's current Windows state, including radio
access and the normal diagnostic DNS probes. It never requests a repair or changes
sharing. Keep the network and hotspot stable. Use -Cases 'session,dpi' or
-Windows -Cases 'windows-sources,windows-diagnose' to isolate workloads.

The first two invocations of each workload warm up the process. Timings show the
median and nearest-rank p95 of per-operation batch averages in milliseconds.
Allocation figures cover only the calling thread. The session opens a hidden
window, refreshes it, starts a simulated hotspot, polls, runs diagnostics and
stops sharing. The two DPI cases alternate between 96 and 144. The full export
uses two nearly full 512 KiB logs. The fresh-cache case removes its own test DLL
before each extraction and verification. The process case starts a new EXE for
each status read. Neither case clears the OS file cache.

For comparisons run the same harness against both source directories using
-Source, alternating their order. Use revisions with compatible test helpers.
Keep the raw output locally. Compare the same cases and batch sizes, check
correctness separately and report regressions alongside improvements.

## Automated

The test build runs the README setup offline with 18 sandboxed installer tests
using synthetic release files and a simulated Start menu. It checks clean
installation, upgrades, corrupted downloads, incorrect asset digests, missing
digests, rate-limit errors, elevated-session refusal, TLS 1.2 preservation,
malformed tags, running copies, missing framework metadata, manifest mismatches
and rollback when file replacement or shortcut creation fails.
`tests/OptimizationTests.cs` covers EXE replacement and locking, startup
verification, malformed SSID rejection, direct QR rendering, atomic and async
support ZIP exports, duplicate connection query avoidance, filtering both logs,
timeout and cancellation paths, and password and QR visibility.
`tests/EdgeCaseTests.cs` covers 1.3.3 and 1.3.4 security/concurrency/Windows/UI/native
fixes plus rarely used Windows paths (power saving, metered/roaming consent,
WPA3/6 GHz fallbacks, multi-adapter/VPN switching, Modern Standby suspend/resume,
VPN route and DFS/WSL2/firewall diagnostics, `hosts.ics` parsing, plain-verb
`--admin` bitmasks, custom ICS gateways, private clipboard sequence clearing,
version-metadata sync, 8-device limits, tray startup, and theme transitions).

`tests/HardeningTests.cs` covers canceled and stale data approvals, unconfirmed
password changes, changing credentials during a repair, invalid device IDs,
native cache paths, address redaction and incomplete or oversized export inputs.
The UI tests also verify password hiding on focus loss and the safe default
button for the driver-repair confirmation.

Run with `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 test`.
It builds the Rust core for x86, x64 and ARM64, runs 26 Rust tests on the host
architecture (x64 or ARM64), then runs the net48 xUnit suite (including
`tests/SecurityCliTests.cs`) excluding `HardwareTests`.
`cargo fmt --check` and `cargo clippy --release --locked --target
x86_64-pc-windows-msvc --all-targets -- -D warnings` also pass in `native/`.

Controller tests use `FakeWindows`. Native integration tests include read-only
adapter and route queries. For a separate read-only hardware check after the
test build, use an explicit filter in PowerShell.

```powershell
try {
    $env:ONECLICK_HARDWARE = '1'
    dotnet test tests -c Release --no-build --filter 'FullyQualifiedName~ReadsThisPc|FullyQualifiedName~DiagnosesThisPc'
    if ($LASTEXITCODE -ne 0) { throw 'Hardware checks failed' }
} finally {
    Remove-Item Env:ONECLICK_HARDWARE -ErrorAction SilentlyContinue
}
```

The separate startup registration test writes to the registry. Keep it out of
read-only runs. The remaining integration scenarios are covered by the manual matrix.

Set `ONECLICK_NATIVE_ARTIFACTS` to a folder and filter to `NativeCoreTests` to record
six warmed timing samples per query on both UI and worker apartments, plus QR PNGs
using test credentials. The same tests run under x86 with
`dotnet test tests -c Release --no-build --filter FullyQualifiedName~NativeCoreTests
-- RunConfiguration.TargetPlatform=x86`. The Rust-to-C# ABI is verified in both
process architectures. ARM64 is cross-compiled only; no ARM64 machine was available.
OpenCV independently decoded all six exported QR PNGs (ASCII, Unicode/delimiters,
maximum credentials on x64 and x86) to their exact expected payloads.

### One or more unit tests per failure mode

Each test sets up the fault in `FakeWindows`, runs the check, and asserts four things:
- the status is Fail or Warn;
- the plain-language text names the cause;
- the right fix is offered;
- running the fix calls the right platform operation and uses UAC only when the
  operation needs admin.

| # | Fault set up in `FakeWindows` | Expected fix |
|---|------------------------------|--------------|
| 1 | Missing, disabled or failed adapter | Device Manager, enable or restart |
| 2 | Wi-Fi radio off; all radios off; Windows accepts but Wi-Fi stays off | Radios API turns Wi-Fi on, no UAC; done only once Wi-Fi reports on within 5 s; airplane mode named as a possible cause |
| 3 | Disabled, stopped or missing services | Restore defaults and start, or open Recovery |
| 3 | ipnat error 31 alone | No problem; the health check stays quiet |
| 3 | ipnat error 31 after a refused start or a drop | Restart driver and services, verify startup; on failure treat the driver as stuck and offer a reboot |
| 3 | IPNAT unload failure (Kernel-PnP 1080) since boot | Offer only a reboot, run last in Fix all; no driver restart; stop turning the hotspot back on |
| 4 | No internet profile; profile appears after 30 s; never appears; turned off while waiting; at sign-in, appears after 2 minutes | Countdown, retry for 120 s, then explanation (fake clock); turning off ends the wait; at sign-in or after Windows turned it off, turns on when a connection comes |
| 5 | Internet profile is WireGuard, Surfshark, Tailscale or vEthernet; physical Ethernet also up | Default is the physical source; picker lists all; the choice is remembered; a chosen VPN can be swapped back from Diagnose |
| 6 | Power saving on; hotspot drops while wanted | Disable offered; restart after the drop; a drop after 5 minutes with no devices is put down to power saving |
| 7 | Power management allows turn-off; setting can't be read; driver doesn't offer it; registry set but driver unconfirmed | Change and adapter restart through UAC; no fix for the last two |
| 8 | 5 GHz chosen but unsupported; PC on 2.4 GHz Wi-Fi, shared or not, with 5 GHz chosen | Offer "Use any band" (Auto) |
| 8 | Running hotspot on Auto, phone cannot see it | Offer 2.4 GHz separately from Fix all. Confirm, restart once, preserve credentials and security, verify on the phone |
| 9 | SSID of 33 bytes; passwords of 7 and 64 characters; non-ASCII; WPA3 unsupported; 6 GHz without WPA3 | Rejected before applying; WPA2 fallback, with any band on 6 GHz; settings written only once the hotspot is off, then read back |
| 10 | Policy, carrier, edition or hardware restriction | Relevant settings, policy unchanged |
| 11 | Any interface that's up, VPNs and virtual switches included, on the hotspot's range or gateway address; custom ICS scope | Network selection |
| 11 | Ordinary Wi-Fi adapter name, no HomeNet flags, running ICS owns DHCP on its manual gateway, no upstream gateway | Ignore only that binding. Still report any other overlapping address |
| 12 | Missing IPv4 address or DNS failure; a device outside the hotspot's range; Windows counts more devices than it lists | Name the firewall, open firewall settings; can't check when the list is short |
| 13 | 8/8 clients; count unknown | Limit shown, open Mobile hotspot to review devices; can't check |
| 14 | Cost Variable, Fixed or unknown; WWAN profile; roaming; network changes on the same adapter | Confirmation required before start; remembered per network, asked again when roaming, over the limit or unidentified |
| 15 | Wake from sleep; Windows' internet moves to another connection; a VPN connects; sharing driver stuck or DNS unanswered while on; start at sign-in on or off; Windows refuses a startup write | Restart after drops, which don't count for a minute after waking or a network change; the hotspot follows a better connection but not a VPN; a broken running hotspot is reported within a minute; Diagnose offers to enable startup, and registry failures are explained |
| 16 | Settings page blocked; PC set to restart after Fix all | Open the page after attempting upstream repairs; not before a restart |
| 17 | Standard user declines UAC | Show skipped repairs and finish non-admin fixes |

### Fix all with FakeWindows

- Combine a faulty adapter, adapter power saving, Wi-Fi off, disabled services,
  error 31 after a refused start, unsupported band and security, idle timeout and
  startup off. Expect one
  confirmation and one elevated launch. Cancel before elevation changes nothing.
  Check the shared adapter restart, dependency order, single settings save, progress,
  per-row results and full recheck. Open each manual destination once at the end.
- Check mixed helper failure bits and declined UAC. Reject other services, arbitrary
  stop commands, other devices and extra driver arguments. Stop icssvc, SharedAccess
  and ipnat in that order. Start them in reverse order. Try to restore both services
  even if a start fails.
- Simulate a Wi-Fi driver reset leaving ipnat stopped with error 31. Even a helper
  success must fail verification if the driver is stopped, still reports 31 or
  the hotspot cannot start. Show the Fast Startup note and offer a full restart.
  Reboot only with consent, only after failed verification and only as the last step.
  Test a successful start with the hotspot initially on and off, plus a change of
  metered connection between confirmation and testing. A driver the repair couldn't
  start stays stuck at the next Check again, with only the restart offered.
- With an IPNAT unload failure since boot, Fix all lists only Restart the PC for the
  driver, runs no elevated driver operation and restarts after the other fixes. Error
  31 with no unload failure and no refused start is OK.
- Leave **Fix all** disabled when only uncertain or skipped checks remain. Check
  the footer wraps at 480 pixels in light and dark modes at all four scales.

### Other units

- **Start flow:** radio on, then source (picked again on each attempt), then metered
  confirmation, then start; Turn off is never blocked. One change runs at a time; Turn
  on or off during one decides the end state, and other changes are refused. A start
  that timed out and that Windows completes within 2 minutes is kept, or turned off if
  Turn off came meanwhile.
- **Following the connection:** a network change, or 30 s, re-picks what to share and
  restarts the hotspot on a new pick; the same pick at a new cost asks again.
- **Windows calls:** a call that times out is canceled; a read that hangs gives up after
  30 s (2 minutes in Diagnose), and polls and Diagnose carry on. An unknown hotspot
  state shows as Checking, is retried once after 45 s, then given up; only Off after On
  counts as a drop.
- **Recovery:** 3 drops in 60 s trigger one recovery, then the app turns the hotspot
  off with an explanation (existing behaviour). A drop while the sharing driver is
  stuck until restart stops at once and says a PC restart is needed; the event log is
  read only while ipnat isn't running, never on healthy polls.
- **Main window lists:** the connection list starts with Automatic, naming what it
  shares, marks VPNs, virtual adapters and connections without internet, and keeps a
  remembered connection that isn't connected; bands and security types are the
  adapter's plus the one set now, marked when unsupported.
- **Diagnose window:** every check is listed with its verdict, problems first; each
  problem the app can fix has a button under it; a fix runs, then every check runs
  again; a declined UAC prompt is said; restarting the PC asks first.
- **Support bundle:** SSID, password, the names of Wi-Fi and cellular networks now and
  when Diagnose ran, MACs (`:`/`-`/bare), IPv4 and IPv6 are all redacted; the zip
  contains the log, diagnostics and unmodified dependency notices.
- **Rust core:** invalid buffers, UTF-8 SSID byte limits, passphrase rules, subnet
  boundaries, source ordering, DNS response matching, QR pixel bounds and escaping, SAE
  in a WPA3-only join code, and a Wi-Fi adapter judged by its driver, a working one
  first.
- **Background work:** a delayed poll cannot overwrite a later Turn off; duplicate
  polls do not overlap; diagnostics can wait without blocking their caller.
- **Elevated helper:** touches only the Wi-Fi adapter, hotspot services and ipnat.
  Refused operations are reported individually.
- **Startup:** opt-in hardware test checks the quoted EXE path and `--tray` argument,
  enabled/disabled/empty approval records, re-enabling, a moved EXE and removal.
- **Portable release:** the EXE launches from a directory with no companion files;
  startup and diagnostics do not require an installed package.
- **Layout:** real WinForms controls are measured at simulated 100%, 125%, 150% and
  200% scaling, with narrow, normal, wide and short windows. Checks cover overlapping
  controls, clipped labels, QR size, device columns, scrolling to the Diagnose
  button, diagnostic heading fonts and visible footer actions. Set
  `ONECLICK_LAYOUT_ARTIFACTS` to a folder to save control-rendered PNGs for inspection.
- **Main window updates:** an unchanged poll neither lays out nor repaints the
  window; an older read of the saved network cannot replace a newer one; the fields
  fill even when the QR code can't be drawn; a failed save leaves them usable; the
  window can be disposed twice, as Exit does; the connection list and Keep checkbox
  follow Windows on activation and network changes; dark mode
  colors the window, banner, accent toggle and secondary text, and high contrast
  keeps the system's colors and button.
- **Log:** rotation at the size limit, and no secrets written. A non-local log folder logs
  nothing, an elevated copy never logs to the user's folder, and the elevated helper logs
  nothing.
- **Elevated helper:** an empty, oversized, unknown or repeated verb batch returns -1 with no
  Windows call; `AdminArguments` refuses the same batches.
- **Command line:** `CliCommand.Parse` covers each switch and invalid input (exit 2).
  `RunHeadlessCommand` maps on, off and toggle to replies 0, 4 (metered, no one to ask), 5 (busy)
  and 6, and never asks a question or waits for internet.
- **Auto-off:** arming on start and on finding the hotspot on, the 5-minute warning, expiry in a
  poll and at the next start, sleep through expiry (recovery canceled, radio stopped at the next
  poll), the wall clock set back, a countdown kept through a connection switch and settings save,
  and clearing on Turn off and external Off. `AutoOffAt` is fixed under `FakeClock`.
- **New-device alert:** `ClientsComplete` only for a full list on a running hotspot; a failed
  device read keeps Windows' count; the first complete list is a silent baseline; several joins
  make one count-only notification; nothing is remembered once the hotspot is off.
- **Secrets:** Generate fills a valid password without saving or revealing it and keeps WPA3;
  `SecretTextBox` routes copy through the private clipboard and ignores cut; the copy buffer
  is wiped; sleep hides the secrets and clears a copied password.
- **Docs:** `docs/TROUBLESHOOTING.md` has a section for each Diagnose check, with its
  name, in Diagnose's order.

## Manual matrix

Each cell is the smoke run plus the failure-mode scenarios that apply. Mark each one
pass, fail or not run, with the build number.

| Axis | Values |
|------|--------|
| OS | Windows 10 1607–1809 / LTSC 2019 (x64); Windows 10 22H2 x64; Windows 11 23H2 x64; Windows 11 24H2+ x64; Windows 11 ARM64; Linux (NetworkManager + GTK4/libadwaita); macOS 13–15 |
| Wi-Fi chipset | Realtek; Intel; MediaTek; Qualcomm |
| Source | Ethernet; Wi-Fi 2.4 GHz; Wi-Fi 5 GHz; VPN (WireGuard, Surfshark, Tailscale); cellular/metered |
| Account | Administrator (UAC); standard user (over-the-shoulder UAC) |

**Smoke run:** build with `./build.ps1 build`, copy only `out\OneClickHotspot.exe`
to an empty directory and run it, then:
1. Turn on, and connect a phone that loads a page.
2. Tray left click turns it off.
3. Start at login: sign out and back in.
4. Sleep for 2 minutes, then resume.
5. Diagnose: all pass.
6. Export the support bundle and inspect the redaction; View log opens the log.
7. Exit, replace the EXE at the same path, reopen and confirm saved choices remain.
8. Disable startup, exit and delete the EXE. Confirm its Run/StartupApproved values
   are gone. The local app settings and logs can be deleted manually; Windows network
   settings remain as chosen. No package or scheduled cleanup task is created.

**How to set up each failure mode by hand:**

| # | Setup | Revert |
|---|-------|--------|
| 1 | Device Manager: disable the adapter | Re-enable it |
| 2 | Turn airplane mode on | Turn it off |
| 3 | Run `sc config icssvc start= disabled` as admin | Run `sc config icssvc start= demand` |
| 4 | Unplug the cable during the countdown | Plug it back in |
| 5 | Connect a VPN | Disconnect it |
| 6 | Turn Settings > Mobile hotspot > Power saving on; wait 5 minutes with no clients | Turn it off |
| 7 | Device Manager > adapter > Power Management: allow turn-off | Untick it |
| 8 | Set the band to 5 GHz while connected to 2.4 GHz Wi-Fi | Set the band to Any |
| 9 | Pick WPA3 on an adapter that lacks it | Pick WPA2 |
| 10 | Set the policy `NC_ShowSharedAccessUI=0` on a domain PC | Remove the policy |
| 11 | Set the router LAN to 192.168.137.0/24 | Restore it |
| 12 | Install a third-party firewall and block DHCP | Uninstall it |
| 13 | Connect 8 devices | Disconnect them |
| 14 | Settings: set the connection as metered | Unset it |
| 15 | Sleep, hibernate, Fast Startup boot, `pnputil /restart-device`; unplug the shared cable while on Wi-Fi | Plug it back in |
| 16 | Disable icssvc, then open `ms-settings:network-mobilehotspot` | Re-enable it |
| 17 | Use a standard account; decline UAC | Nothing to revert |

**Look and access, on each OS:**

| Check | Pass when |
|-------|-----------|
| Dark and light mode, switched in Settings while the windows are open | The main window, Diagnose, tray menu and title bars follow at once; column headings stay readable |
| High contrast (Aquatic, Desert) | Every window uses the contrast theme's colors |
| Keyboard only | Tab reaches every control in reading order; Alt+T turns the hotspot on or off; Win+B, then Enter on the icon, opens the tray menu; in Diagnose, Tab reaches the results, and the arrow and Page keys scroll them; Esc closes Diagnose |
| Narrator | Fields are read with their labels; a status change is read once, not every second of the countdown; a new message is read; Diagnose reads its summary, and each fix button with its check |
| Display scaling 125%, 150%, 200% | Text is sharp; nothing is clipped; the UAC shield doesn't cover the fix button's text |
| Multiple monitors at 150% and 200% | Launching on or dragging `One Click Hotspot`, `Diagnose`, and `Confirm repairs` across monitors with different DPI scaling triggers `WM_DPICHANGED`, keeps fonts, controls, UAC shields, and the QR code crisp with zero overlap or clipping, and shrinks cleanly when moving back from 200% to 100% |
| Modern Standby lid cycle | Recovery waits for the network after resume. Simply turning off a monitor does not pause recovery |
| Capture and Magnifier | Show a test password or QR code and check recording, screenshots and Magnifier. Check capture again after hiding both |
| Lock screen | With the new-device alert on, lock the PC and join a phone. The notification only gives a count. The tray tip never shows the network name |
| Command line | From cmd and PowerShell, `--status`, `--on`, `--off`, `--toggle` and an invalid switch print to the console and return the documented exit codes, with the app running and not running, and with an elevated copy running (exit 5) |
| Auto-off through sleep | Set 30 minutes, turn on, sleep for 35 minutes, wake: the hotspot stays off and the message says auto-off turned it off |

This PC covers Windows 11 x64, Realtek and Ethernet. Its displays run at 100%.
Automated layout checks simulate larger fonts and scaled controls; changing Windows'
actual display scaling and moving between monitors still need manual checks.
Automated CI covers Windows (`windows-2025` in `.github/workflows/release.yml`),
Linux (`ubuntu-latest` Rust unit tests + C11 GTK4/libadwaita build + CLI/installer smoke checks), and
macOS (`macos-latest` Swift `XCTest` + AppKit app/helper build + CLI smoke checks in `.github/workflows/platforms.yml`).
Other hardware, older Windows 10 builds (1607–22H2), and live Linux/macOS Wi-Fi chipset combinations remain untested on physical hardware here.
