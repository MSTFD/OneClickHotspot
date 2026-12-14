# One Click Hotspot

[MIT license](LICENSE) · [Privacy](docs/PRIVACY.md) · [Release notice](docs/NOTICE.md) · [Third-party licenses](docs/THIRD-PARTY-NOTICES.txt)

A free, portable Windows mobile-hotspot app. All features are free, with no account,
licence key, paid tier, ads or telemetry. No installer or certificate setup is needed.
Linux and macOS ports are in the source tree but not released yet; see
[Native Linux and macOS ports](#native-linux-and-macos-ports).

## Install with an AI assistant

On Windows 10 or 11, copy the whole prompt below into an AI assistant that can
run PowerShell on your PC. The repository link is included.

```text
Install One Click Hotspot for my Windows account from
https://github.com/slowcooker648/OneClickHotspot

1. Check for .NET Framework 4.8 or newer. If the app is already running,
   ask me to exit it from the tray before updating.
2. Use the PowerShell instructions in the README to download the latest
   stable release. Check all four GitHub asset digests, then verify the EXE,
   license and notices against SHA256SUMS.txt. Stop if verification fails.
3. Put the verified files in %LOCALAPPDATA%\Programs\OneClickHotspot
   and create a Start menu shortcut. Tell me the version and install path.
4. Open the app. Leave hotspot activation and startup settings to me.
   Don't request admin access, disable security checks or bypass warnings.
```

The EXE is **unsigned**. Browser downloads may show a downloaded-app warning, and
Windows Smart App Control evaluates unsigned binaries regardless. The checksums
confirm the files match the release; if you have the GitHub CLI (`gh`), you can also
verify build provenance with `gh attestation verify OneClickHotspot.exe --repo slowcooker648/OneClickHotspot --signer-workflow slowcooker648/OneClickHotspot/.github/workflows/release.yml`.
If your assistant can only chat, use the commands below or
[download the portable EXE](https://github.com/slowcooker648/OneClickHotspot/releases/latest).

<details>
<summary>PowerShell instructions for the assistant or manual setup</summary>

Run this block in a regular Windows PowerShell window. It downloads the release
to a temporary folder and checks all four files before installing them.

```powershell
& {
    $ErrorActionPreference = 'Stop'
    $origTls = [Net.ServicePointManager]::SecurityProtocol
    try {
        if ($origTls -ne [Net.SecurityProtocolType]::SystemDefault -and
            -not ($origTls -band [Net.SecurityProtocolType]::Tls12)) {
            [Net.ServicePointManager]::SecurityProtocol = $origTls -bor [Net.SecurityProtocolType]::Tls12
        }
        $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
        if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Run this in a regular (non-administrator) PowerShell window.'
        }
        $framework = 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full'
        $net = Get-ItemProperty -LiteralPath $framework -ErrorAction SilentlyContinue
        if (-not $net -or -not $net.PSObject.Properties['Release'] -or $net.Release -lt 528040) {
            throw 'Install .NET Framework 4.8 or newer first.'
        }
        $dest = Join-Path $env:LOCALAPPDATA 'Programs\OneClickHotspot'
        $running = @(Get-Process OneClickHotspot -ErrorAction SilentlyContinue | Where-Object {
            $_ -and (-not $_.PSObject.Properties['Path'] -or -not $_.Path -or $_.Path -eq (Join-Path $dest 'OneClickHotspot.exe'))
        })
        if ($running.Count -gt 0) {
            throw 'Choose Exit from the One Click Hotspot tray menu, then run this block again.'
        }

        $repo = 'slowcooker648/OneClickHotspot'
        try {
            $release = Invoke-RestMethod "https://api.github.com/repos/$repo/releases/latest" -UseBasicParsing
        } catch {
            $resp = if ($_.Exception.PSObject.Properties['Response']) { $_.Exception.Response } else { $null }
            $code = if ($resp -and $resp.PSObject.Properties['StatusCode']) { [int]$resp.StatusCode } else { 0 }
            if ($code -in 403, 429) {
                throw 'GitHub rate limit reached; try again later or download from the Releases page.'
            }
            throw
        }
        if (-not $release -or -not $release.PSObject.Properties['tag_name'] -or
            -not $release.PSObject.Properties['assets']) { throw 'Missing release metadata.' }
        $tag = $release.tag_name
        if ($tag -isnot [string] -or $tag -cnotmatch '^v[0-9]+\.[0-9]+\.[0-9]+\z') { throw 'Unexpected release tag.' }
        $url = "https://github.com/$repo/releases/download/$tag"
        $files = @('OneClickHotspot.exe', 'LICENSE', 'THIRD-PARTY-NOTICES.txt')
        $temp = Join-Path $env:TEMP ([guid]::NewGuid().ToString())
        $verified = @{}
        New-Item -ItemType Directory -Path $temp | Out-Null
        try {
            foreach ($file in $files + 'SHA256SUMS.txt') {
                $asset = @($release.assets | Where-Object {
                    $_ -and $_.PSObject.Properties['name'] -and $_.name -is [string] -and $_.name -ceq $file
                })
                if ($asset.Count -ne 1) { throw "Missing or duplicate release asset $file." }
                $path = Join-Path $temp $file
                Invoke-WebRequest "$url/$file" -UseBasicParsing -OutFile $path
                $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
                $hasDigest = $asset[0].PSObject.Properties['digest'] -and $asset[0].digest -is [string] -and $asset[0].digest
                if (-not $hasDigest) {
                    throw "Release asset $file has no GitHub digest."
                }
                if (-not [string]::Equals($asset[0].digest, "sha256:$hash", [StringComparison]::OrdinalIgnoreCase)) {
                    throw "GitHub digest mismatch for $file."
                }
                $verified[$file] = $hash
            }
            $sums = @(Get-Content -LiteralPath (Join-Path $temp 'SHA256SUMS.txt'))
            if ($sums.Count -ne $files.Count) { throw 'Unexpected checksum manifest.' }
            foreach ($file in $files) {
                $hash = $verified[$file]
                if ($sums -notcontains "$hash  $file") { throw "Checksum failed for $file." }
            }
            New-Item -ItemType Directory -Path $dest -Force | Out-Null
            $all = $files + 'SHA256SUMS.txt'
            $staged = @{}
            $backups = @{}
            $created = @()
            $kept = @()
            try {
                foreach ($file in $all) {
                    $stage = Join-Path $dest ([guid]::NewGuid().ToString() + '.tmp')
                    $staged[$file] = $stage
                    [IO.File]::Copy((Join-Path $temp $file), $stage)
                    if ((Get-FileHash -LiteralPath $stage -Algorithm SHA256).Hash -ne $verified[$file]) {
                        throw "Copy verification failed for $file."
                    }
                }
                foreach ($file in $all) {
                    $target = Join-Path $dest $file
                    $stage = $staged[$file]
                    if ([IO.File]::Exists($target)) {
                        # Noted first: a replace that fails halfway can leave the old file here.
                        $bak = Join-Path $dest ([guid]::NewGuid().ToString() + '.bak')
                        $backups[$target] = $bak
                        [IO.File]::Replace($stage, $target, $bak)
                    } else {
                        [IO.File]::Move($stage, $target)
                        $created += $target
                    }
                    $staged.Remove($file)
                }
                $menu = [Environment]::GetFolderPath('Programs')
                if (-not $menu) { throw 'The Start menu folder is unavailable.' }
                $shell = New-Object -ComObject WScript.Shell
                $shortcut = $shell.CreateShortcut((Join-Path $menu 'One Click Hotspot.lnk'))
                $shortcut.TargetPath = Join-Path $dest 'OneClickHotspot.exe'
                $shortcut.Arguments = ''
                $shortcut.WorkingDirectory = $dest
                $shortcut.Save()
            } catch {
                $failure = $_
                foreach ($entry in $backups.GetEnumerator()) {
                    if (-not [IO.File]::Exists($entry.Value)) { continue }
                    try {
                        if ([IO.File]::Exists($entry.Key)) {
                            [IO.File]::Replace($entry.Value, $entry.Key, [NullString]::Value)
                        } else {
                            [IO.File]::Move($entry.Value, $entry.Key)
                        }
                    } catch {
                        $kept += $entry.Value
                        Write-Warning "Couldn't restore $($entry.Key); the old copy is $($entry.Value)."
                    }
                }
                foreach ($path in $created) {
                    try { [IO.File]::Delete($path) } catch { }
                }
                throw $failure
            } finally {
                foreach ($path in @($staged.Values) + @($backups.Values)) {
                    if ($kept -notcontains $path) {
                        try { [IO.File]::Delete($path) } catch { }
                    }
                }
            }
            "Installed One Click Hotspot $tag in $dest"
        } finally {
            foreach ($file in $files + 'SHA256SUMS.txt') {
                Remove-Item -LiteralPath (Join-Path $temp $file) -ErrorAction SilentlyContinue
            }
            try { [IO.Directory]::Delete($temp) } catch { }
        }
    } finally {
        [Net.ServicePointManager]::SecurityProtocol = $origTls
    }
}
```

</details>

Open **One Click Hotspot** from Start and choose **Turn on** when you're ready to share.

## Use it

1. Put `OneClickHotspot.exe` somewhere you want to keep it and open it.
2. Click **Turn on**. Choose **Show** to read the password and join from your phone,
   or choose **Show QR code** and scan it.
3. Left-click its tray icon to turn the hotspot on or off. Right-click for the window,
   the QR code, **Copy password**, Diagnose, startup setting or Exit. Closing the window
   leaves the tray icon running.

**Generate** next to the password makes a new random password. It isn't saved until
you choose **Save**. Saving a new password while devices are connected asks first,
because they disconnect and must rejoin. To remove every device, generate a new
password and save. **Turn off automatically** turns the hotspot off 30 minutes to 4
hours after it comes on. The time counts through sleep, and a warning comes 5
minutes before. **Alert when a new device joins** is off by default. When it's on, a
notification says how many devices joined that hadn't connected this session. It
never names them. The header shows the saved security and band, and suggests WPA3
when the adapter supports it.

From a terminal or script:

| Command | Does | Exit code |
|---|---|---|
| `OneClickHotspot --status` | Prints `state=on clients=1 max=8` | 0 on, 3 off, 1 otherwise |
| `OneClickHotspot --on`, `--off`, `--toggle` | Asks the running copy, or acts without a window | 0 done, 1 native library or runtime error, 4 metered connection needs a yes in the window, 5 busy or running as administrator, 6 failed |

Anything else prints the usage and exits with 2. The commands never ask a question
or wait for internet; standalone CLI runs exit once done without maintaining the auto-off timer.

If Windows says **On** and your phone can't see the hotspot, open **Diagnose**,
find **Wi-Fi band**, and choose **Use 2.4 GHz**. Confirm the brief restart, then
refresh Wi-Fi on your phone. The app keeps your name, password and security mode.
This option appears when the adapter supports 2.4 GHz and the hotspot is set to
another band or Auto. You can also select 2.4 GHz in the main window and save.

The status bar keeps **Diagnose** and the power button together. Network settings,
the QR code, sign-in options and connected devices have separate sections. Both
windows resize and scroll, follow Windows' text size setting, and adapt to light,
dark and high-contrast themes.

The password and QR code hide together after 30 seconds or when the window
loses focus, and Windows is asked to leave the window out of screen capture while
either is shown. **Copy** puts the password on the clipboard without clipboard
history or cloud sync, and clears it after 60 seconds or on exit if unchanged.
Treat the password and QR code like a secret. If Windows can't verify a settings
change after stopping the hotspot, review the settings and turn it back on manually.

Version 1.3.9 uses an embedded Rust core (ABI 4) for adapter/service/device
operations, neighbor lookup, VPN route detection, Wi-Fi frequency checks, tri-state
DNS probes, network validation, source selection and QR pixels. On cache hits, the
native manifest lets startup verify the cached DLL without decompressing the
embedded archive. The app refreshes connections and saved network settings in
the background. It pauses recovery during suspend and lets the network settle
after a wake. On Modern Standby systems, a long gap between checks while the
display is off also triggers this delay. In the tray with nothing changing,
the real timer interval widens to 15 seconds.

**Start at sign-in** is optional and off by default. It starts this EXE in the tray and
turns the hotspot on after you sign in to Windows; if no connection has internet within
2 minutes, it turns on when one comes. If you move the EXE, enable the option again
from its new location. **Keep hotspot on with no devices** controls Windows' idle
timeout.

One change runs at a time. While the hotspot turns on or off, saves settings or
repairs, other changes ask you to wait; Turn on and Turn off still count, and the last
one decides unless a settings change cannot be verified. While the hotspot is on,
the app checks which connection to share when
the network changes and every 30 seconds, and restarts the hotspot on a new one. Out
of sight, in the tray or minimized, a hotspot with nothing changing is read every 15
seconds instead of every 3; a network change, a drop, a start or a wake brings back
3-second reads. The device list, saved network and connections are read when the
window is shown; the tray tip shows Windows' device count meanwhile. If
Windows stops saying whether the hotspot is on, the window shows *Checking the
hotspot...*; after 45 seconds the app tries once more, then stops. Saving the network
name, password, band or security turns the hotspot off first, then checks that
Windows kept them. The 6 GHz band needs WPA3 security. A WPA3-only hotspot's QR code
says so (SAE), as phones can't join it as WPA2.

In **Diagnose...**, choose an individual fix or **Fix all** to review the repairs for
current problems and warnings. Adapter, service and driver repairs share one Windows
administrator prompt. Diagnose checks again and shows each result. If the internet
sharing driver stays stuck, you can choose to restart the PC. See
[Troubleshooting](docs/TROUBLESHOOTING.md) for the checks and manual steps.

Requires Windows 10 version 1607 or later, or Windows 11, with .NET Framework 4.8 and
a compatible Wi-Fi adapter. Windows 10 hasn't been tested on a real PC yet. Before
version 1903 the band setting is unavailable, and before 2004 so is **Keep hotspot on
with no devices**; on those versions the window title bar also stays light. The
EXE carries x86, x64 and ARM64 builds of its native core; the ARM64 build is compiled
but untested on real ARM64 hardware. Each release includes the unsigned EXE,
`LICENSE`, `THIRD-PARTY-NOTICES.txt` and `SHA256SUMS.txt`. Windows may display
its usual downloaded-app warning.
Updates are manual: exit the app and replace the EXE at the same path.

## Native Linux and macOS ports

The source tree also has native ports built on the same Rust core (`native/`). They
aren't part of any release yet and haven't run on real Linux or Mac hardware; CI
builds and tests them on every push. Build them from source with the steps in each
README.

- **Linux (`linux/`):** a command-line tool and background service
  (`oneclick-hotspot`) that drives NetworkManager, with a GTK4 + libadwaita window
  (`oneclick-hotspot-gui`). Repairs ask for an administrator password through
  Polkit. See [linux/README.md](linux/README.md).
- **macOS (`macos/`, macOS 13 or later):** a menu-bar app with a small privileged
  helper for Internet Sharing. The Mac must get its internet over Ethernet, a USB or
  Thunderbolt adapter or an iPhone USB tether, because its Wi-Fi can't join a
  network and host one at the same time. On macOS 14 and later, showing the current
  Wi-Fi name needs Location Services. See [macos/README.md](macos/README.md).

## Local data and removal

The app keeps its connection choice, metered-data consent for each network, auto-off
time and new-device alert choice under `HKCU\Software\OneClickHotspot`, and local logs
under `%LOCALAPPDATA%\OneClickHotspot`. A copy running as administrator logs under
Program Files; if either folder isn't on a local drive, nothing is logged. On first
use, the EXE extracts its matching Rust library to a hash-verified `native` cache inside that folder. Elevated runs use
`OneClickHotspot\native` under the process's Program Files folder. You can delete
that cache with administrator rights after exiting. No separate DLL, Rust
installation or Visual C++ runtime installer is needed to run the app. Support
bundles are exported only when you choose
to save one; the app does not upload them. Wi-Fi credentials stay in Windows' hotspot
configuration. DNS checks ask the hotspot gateway to resolve Microsoft's
connectivity host and retry with `example.com` if the reply has no usable address.

To remove the app, turn off **Start at sign-in**, choose **Exit** in the tray menu and
delete the EXE. If you used the PowerShell setup, remove the
`%LOCALAPPDATA%\Programs\OneClickHotspot` folder and the **One Click Hotspot**
shortcut in your Start menu. You can also remove the above app settings and log folder. Hotspot,
service and adapter settings you changed remain in Windows; there is no background
uninstaller or scheduled cleanup task.

## Build and test

Use a .NET SDK that supports this SDK-style .NET Framework project (this checkout
uses .NET 10). The build uses `.dotnet\dotnet.exe` when present, or `dotnet` on PATH.
Install Rust through rustup and MSVC Build Tools with the Windows SDK and x86, x64
and ARM64 libraries. `native/rust-toolchain.toml` pins Rust 1.100.1 and all three
targets. A repo-local `.rust/cargo` / `.rust/rustup` toolchain is used when present.
If only the ARM64 CRT libraries are missing, `native/prepare-arm64.ps1` can download
the pinned Microsoft package, verify its SHA-256, and extract it under `.rust/`.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 test
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 build
```

Build produces `out\OneClickHotspot.exe` with `out\THIRD-PARTY-NOTICES.txt` beside it,
and refreshes `OneClickHotspot.exe` in the repository root. Native libraries and
third-party notices are also gzip-compressed inside the EXE, and the notices are
included in exported support bundles. No signing tools or installer SDK are needed. See
[Test plan](docs/TEST-PLAN.md) for hardware checks and remaining platform coverage.

GitHub Actions (`.github/workflows/release.yml`) runs the same tests and build for each
push to `main`. A `v*` tag publishes the EXE, notices, licence and checksums as a
GitHub release. `.github/workflows/platforms.yml` builds and tests the Linux and
macOS ports on each push.

## Code signing policy

Version 1.3.9 is unsigned. The workflow supports optional two-stage signing (embedded
native DLLs and the final EXE) through
[SignPath.io](https://about.signpath.io) and [SignPath Foundation](https://signpath.org)
when the project has been approved and configured.

The workflow uses the default SignPath artifact configuration for the EXE.
If the DLL archive needs its own configuration, set
`SIGNPATH_NATIVE_ARTIFACT_CONFIGURATION_SLUG` to its slug. The signed archive
must preserve the `x64`, `x86` and `arm64` directories.

- Only release files (the EXE and its embedded native DLLs) built by this
  repository's GitHub Actions workflow from its own source are signed. Each signing request is approved manually.
- Committers and reviewers: [slowcooker648](https://github.com/slowcooker648).
  Approvers: [slowcooker648](https://github.com/slowcooker648).
- Privacy: this program will not transfer any information to other networked systems
  unless specifically requested by the user or the person installing or operating it.
  Its only network request is the DNS health check sent to the hotspot's own gateway;
  see [Privacy](docs/PRIVACY.md).
