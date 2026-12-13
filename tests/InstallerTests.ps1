# Isolated, offline test harness for the PowerShell install block in README.md.
# Runs entirely inside an ignored out\ temp folder with mocked network, registry,
# process, and shortcut creation. Never launches the app, never triggers UAC,
# never modifies startup entries or real user folders.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$readmePath = Join-Path $repoRoot 'README.md'
$outRoot = Join-Path $repoRoot 'out'

function Get-Sha256Hex {
    param([byte[]]$Bytes)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hashBytes = $sha.ComputeHash($Bytes)
        return ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

function Get-ReadmeInstallerBlock {
    param([string]$Path)
    $content = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
    $matches = [regex]::Matches($content, '(?ms)```powershell\r?\n(.*?)\r?\n```')
    foreach ($m in $matches) {
        $code = $m.Groups[1].Value
        if ($code -match 'api\.github\.com/repos/' -and $code -match 'SHA256SUMS\.txt') {
            return $code
        }
    }
    throw "Could not find the README PowerShell installer block in $Path."
}

function Assert-BlockSafeForOfflineTest {
    param([string]$Block)
    $forbidden = @(
        @{ Pattern = '\bStart-Process\b'; Reason = 'Installer must not launch executables or UAC prompts.' },
        @{ Pattern = '-Verb\s+[''"]?RunAs'; Reason = 'Installer must not request elevation/UAC.' },
        @{ Pattern = '\bSet-ItemProperty\b|\bNew-ItemProperty\b|\bRemove-ItemProperty\b'; Reason = 'Installer must not modify registry/startup settings.' },
        @{ Pattern = 'CurrentVersion\\Run|StartupApproved|Register-ScheduledTask'; Reason = 'Installer must not configure startup entries.' },
        @{ Pattern = '\bInvoke-Expression\b|\biex\b'; Reason = 'Installer must not dynamically evaluate remote strings.' }
    )
    foreach ($rule in $forbidden) {
        if ($Block -match $rule.Pattern) {
            throw "Safety check failed on README installer block: $($rule.Reason)"
        }
    }
}

function Get-StartupSnapshot {
    $runPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    $approvedPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
    $runVal = $null
    $approvedVal = $null
    if (Test-Path -LiteralPath $runPath) {
        $props = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $runPath
        if ($null -ne $props -and $props.PSObject.Properties['OneClickHotspot']) {
            $runVal = [string]$props.OneClickHotspot
        }
    }
    if (Test-Path -LiteralPath $approvedPath) {
        $props = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $approvedPath
        if ($null -ne $props -and $props.PSObject.Properties['OneClickHotspot']) {
            $approvedVal = [Convert]::ToBase64String([byte[]]$props.OneClickHotspot)
        }
    }
    return [PSCustomObject]@{
        Run      = $runVal
        Approved = $approvedVal
    }
}

function New-ReleaseFixture {
    param(
        [string]$Tag = 'v1.3.1',
        [string]$CorruptArtifact = $null,
        [string]$MismatchDigestArtifact = $null,
        [string]$MismatchChecksumArtifact = $null,
        [string]$MissingDigestArtifact = $null
    )

    $exeBytes = [System.Text.Encoding]::UTF8.GetBytes("synthetic-oneclickhotspot-exe-$Tag")
    $licBytes = [System.Text.Encoding]::UTF8.GetBytes("MIT License synthetic fixture")
    $noticesBytes = [System.Text.Encoding]::UTF8.GetBytes("Third-party notices synthetic fixture")

    $artifacts = [ordered]@{
        'OneClickHotspot.exe'     = $exeBytes
        'LICENSE'                 = $licBytes
        'THIRD-PARTY-NOTICES.txt' = $noticesBytes
    }

    # Build SHA256SUMS.txt from the three payload artifacts (optionally altering one checksum).
    $sumLines = New-Object System.Collections.Generic.List[string]
    foreach ($name in $artifacts.Keys) {
        $hash = Get-Sha256Hex $artifacts[$name]
        if ($MismatchChecksumArtifact -eq $name) {
            $hash = ('0' * 64)
        }
        $sumLines.Add("$hash  $name") | Out-Null
    }
    $sumsText = ($sumLines -join "`r`n") + "`r`n"
    $sumsBytes = [System.Text.Encoding]::ASCII.GetBytes($sumsText)

    # What the download endpoint actually serves (may be corrupted in transit).
    $downloads = [ordered]@{
        'OneClickHotspot.exe'     = $exeBytes
        'LICENSE'                 = $licBytes
        'THIRD-PARTY-NOTICES.txt' = $noticesBytes
        'SHA256SUMS.txt'          = $sumsBytes
    }
    if ($CorruptArtifact) {
        $downloads[$CorruptArtifact] = [System.Text.Encoding]::UTF8.GetBytes("corrupted-download-bytes-for-$CorruptArtifact")
    }

    # Build simulated GitHub release metadata with .assets[].name and .assets[].digest (sha256:HEX).
    $assets = @()
    foreach ($name in @('OneClickHotspot.exe', 'LICENSE', 'THIRD-PARTY-NOTICES.txt', 'SHA256SUMS.txt')) {
        $expectedBytes = if ($name -eq 'SHA256SUMS.txt') { $sumsBytes } else { $artifacts[$name] }
        $digestHex = Get-Sha256Hex $expectedBytes
        if ($MismatchDigestArtifact -eq $name) {
            $digestHex = ('f' * 64)
        }
        if ($MissingDigestArtifact -eq $name) {
            $assets += [PSCustomObject]@{
                name                 = $name
                browser_download_url = "https://github.com/slowcooker648/OneClickHotspot/releases/download/$Tag/$name"
            }
        } else {
            $assets += [PSCustomObject]@{
                name                 = $name
                digest               = "sha256:$digestHex"
                browser_download_url = "https://github.com/slowcooker648/OneClickHotspot/releases/download/$Tag/$name"
            }
        }
    }

    $release = [PSCustomObject]@{
        tag_name = $Tag
        assets   = $assets
    }

    return [PSCustomObject]@{
        Tag       = $Tag
        Release   = $release
        Downloads = $downloads
    }
}

function Invoke-SandboxedInstaller {
    param(
        [string]$Block,
        [PSCustomObject]$Fixture,
        [switch]$Upgrade,
        # Files already installed, by name, and one of them held open so it can't be replaced.
        [hashtable]$Existing = @{},
        [string]$Lock = $null,
        [switch]$AsAdmin,
        [switch]$ShortcutFails,
        [switch]$MissingFrameworkVersion,
        [ValidateSet('None', 'Installed', 'Portable', 'Unknown')]
        [string]$Running = 'None',
        [int]$RateLimitStatus = 0,
        [object]$InitialSecurityProtocol = $null
    )

    New-Item -ItemType Directory -Path $outRoot -Force | Out-Null
    $sandbox = Join-Path $outRoot ("installer-test-" + [guid]::NewGuid().ToString('N'))
    $sandboxTemp = Join-Path $sandbox 'temp'
    $sandboxLocalAppData = Join-Path $sandbox 'localappdata'
    $sandboxDest = Join-Path $sandboxLocalAppData 'Programs\OneClickHotspot'
    New-Item -ItemType Directory -Path $sandboxTemp, $sandboxLocalAppData -Force | Out-Null

    $origTemp = $env:TEMP
    $origLocalAppData = $env:LOCALAPPDATA
    $origSecurityProtocol = [Net.ServicePointManager]::SecurityProtocol
    $tls = @{ During = $null }
    $realShortcutPath = Join-Path ([Environment]::GetFolderPath('Programs')) 'One Click Hotspot.lnk'
    $realShortcutExistedBefore = Test-Path -LiteralPath $realShortcutPath
    $startupBefore = Get-StartupSnapshot

    $recordedShortcuts = New-Object System.Collections.ArrayList
    $restCalls = New-Object System.Collections.ArrayList
    $downloadCalls = New-Object System.Collections.ArrayList
    $blockedCalls = New-Object System.Collections.ArrayList
    $held = $null

    try {
        if ($null -ne $InitialSecurityProtocol) {
            [Net.ServicePointManager]::SecurityProtocol = $InitialSecurityProtocol
        }
        if ($Upgrade) {
            [IO.Directory]::CreateDirectory($sandboxDest) | Out-Null
            [IO.File]::WriteAllText((Join-Path $sandboxDest 'OneClickHotspot.exe'), 'older version')
        }
        foreach ($name in $Existing.Keys) {
            [IO.Directory]::CreateDirectory($sandboxDest) | Out-Null
            [IO.File]::WriteAllBytes((Join-Path $sandboxDest $name), [byte[]]$Existing[$name])
        }
        if ($Lock) {
            $held = [IO.File]::Open((Join-Path $sandboxDest $Lock), 'Open', 'Read', 'Read')
        }
        $env:TEMP = $sandboxTemp
        $env:LOCALAPPDATA = $sandboxLocalAppData

        # Define offline/sandboxed mocks in this scope; the scriptblock resolves commands here.
        function Get-ItemProperty {
            param(
                [Parameter(Position = 0)]
                [string]$Path,
                [string]$LiteralPath
            )
            $target = if ($LiteralPath) { $LiteralPath } else { $Path }
            if ($target -eq 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full') {
                if ($MissingFrameworkVersion) { return [PSCustomObject]@{} }
                return [PSCustomObject]@{ Release = 528040 }
            }
            throw "Unexpected Get-ItemProperty call in offline test: $target"
        }

        function Get-Process {
            param(
                [Parameter(Position = 0)]
                [string[]]$Name,
                [Parameter(ValueFromRemainingArguments = $true)]
                $Extra
            )
            if ($Name -and ($Name.Count -eq 1) -and ($Name[0] -eq 'OneClickHotspot')) {
                switch ($Running) {
                    'Installed' { return [PSCustomObject]@{ Path = Join-Path $sandboxDest 'OneClickHotspot.exe' } }
                    'Portable' { return [PSCustomObject]@{ Path = Join-Path $sandbox 'OneClickHotspot.exe' } }
                    'Unknown' { return [PSCustomObject]@{} }
                }
                return
            }
            throw "Unexpected Get-Process call in offline test: $($Name -join ', ')"
        }

        function Invoke-RestMethod {
            param(
                [Parameter(Position = 0)]
                [string]$Uri,
                [switch]$UseBasicParsing,
                [hashtable]$Headers,
                [Parameter(ValueFromRemainingArguments = $true)]
                $Extra
            )
            $restCalls.Add($Uri) | Out-Null
            $tls.During = [Net.ServicePointManager]::SecurityProtocol
            if ($Uri -ne 'https://api.github.com/repos/slowcooker648/OneClickHotspot/releases/latest') {
                throw "Unexpected Invoke-RestMethod URI: $Uri"
            }
            if ($RateLimitStatus -ne 0) {
                $ex = New-Object System.Net.WebException("HTTP $RateLimitStatus")
                Add-Member -InputObject $ex -NotePropertyName Response -NotePropertyValue ([PSCustomObject]@{ StatusCode = $RateLimitStatus }) -Force
                throw $ex
            }
            return $Fixture.Release
        }

        function Invoke-WebRequest {
            param(
                [Parameter(Position = 0)]
                [string]$Uri,
                [switch]$UseBasicParsing,
                [string]$OutFile,
                [hashtable]$Headers,
                [Parameter(ValueFromRemainingArguments = $true)]
                $Extra
            )
            $downloadCalls.Add($Uri) | Out-Null
            $prefix = "https://github.com/slowcooker648/OneClickHotspot/releases/download/$($Fixture.Tag)/"
            if (-not $Uri.StartsWith($prefix, [System.StringComparison]::Ordinal)) {
                throw "Unexpected Invoke-WebRequest URI: $Uri"
            }
            if (-not $OutFile) {
                throw "Invoke-WebRequest mock requires -OutFile."
            }
            $fullOut = [System.IO.Path]::GetFullPath($OutFile)
            $fullSandboxTemp = [System.IO.Path]::GetFullPath($sandboxTemp) + '\'
            if (-not $fullOut.StartsWith($fullSandboxTemp, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Refusing to write mock download outside sandbox temp: $fullOut"
            }
            $artifact = $Uri.Substring($prefix.Length)
            if (-not $Fixture.Downloads.Contains($artifact)) {
                throw "Unexpected artifact requested: $artifact"
            }
            [System.IO.File]::WriteAllBytes($fullOut, [byte[]]$Fixture.Downloads[$artifact])
        }

        function New-Object {
            param(
                [Parameter(Position = 0)]
                [string]$TypeName,
                [string]$ComObject,
                [Parameter(Position = 1)]
                [object[]]$ArgumentList,
                [hashtable]$Property,
                [switch]$Strict
            )
            if ($ComObject -eq 'WScript.Shell') {
                $shellMock = [PSCustomObject]@{
                    _Recorded = $recordedShortcuts
                    _Fail = $ShortcutFails.IsPresent
                }
                Add-Member -InputObject $shellMock -MemberType ScriptMethod -Name CreateShortcut -Value {
                    param([string]$ShortcutPath)
                    $item = [PSCustomObject]@{
                        FullName         = $ShortcutPath
                        TargetPath       = ''
                        WorkingDirectory = ''
                        Arguments        = '--tray'
                        Description      = ''
                        IconLocation     = ''
                        Saved            = $false
                        _Fail            = $this._Fail
                    }
                    Add-Member -InputObject $item -MemberType ScriptMethod -Name Save -Value {
                        if ($this._Fail) { throw 'Shortcut creation failed.' }
                        $this.Saved = $true
                    }
                    $this._Recorded.Add($item) | Out-Null
                    return $item
                }
                return $shellMock
            }
            if ($TypeName -eq 'Security.Principal.WindowsPrincipal') {
                $principalMock = [PSCustomObject]@{ _Admin = $AsAdmin.IsPresent }
                Add-Member -InputObject $principalMock -MemberType ScriptMethod -Name IsInRole -Value {
                    param($role)
                    return $this._Admin
                }
                return $principalMock
            }
            if ($TypeName -eq 'System.Net.WebException') {
                return (Microsoft.PowerShell.Utility\New-Object -TypeName $TypeName -ArgumentList $ArgumentList)
            }
            throw "Unexpected New-Object call in offline test (TypeName='$TypeName', ComObject='$ComObject')."
        }

        function Start-Process {
            $blockedCalls.Add('Start-Process') | Out-Null
            throw 'Start-Process must not be called by the README installer block.'
        }

        function Set-ItemProperty {
            $blockedCalls.Add('Set-ItemProperty') | Out-Null
            throw 'Set-ItemProperty must not be called by the README installer block.'
        }

        function New-ItemProperty {
            $blockedCalls.Add('New-ItemProperty') | Out-Null
            throw 'New-ItemProperty must not be called by the README installer block.'
        }

        function Remove-ItemProperty {
            $blockedCalls.Add('Remove-ItemProperty') | Out-Null
            throw 'Remove-ItemProperty must not be called by the README installer block.'
        }

        $output = $null
        $caught = $null
        try {
            $sb = [scriptblock]::Create($Block)
            $output = & $sb
        } catch {
            $caught = $_
        }

        $startupAfter = Get-StartupSnapshot
        if ($startupAfter.Run -ne $startupBefore.Run -or $startupAfter.Approved -ne $startupBefore.Approved) {
            throw 'Startup registry state changed during installer test.'
        }
        $realShortcutExistsAfter = Test-Path -LiteralPath $realShortcutPath
        if ($realShortcutExistsAfter -ne $realShortcutExistedBefore) {
            throw 'Real Start menu shortcut state changed during installer test.'
        }
        if ($blockedCalls.Count -gt 0) {
            throw "Blocked commands were invoked: $($blockedCalls -join ', ')"
        }

        $remainingTempItems = @(Get-ChildItem -LiteralPath $sandboxTemp -Force -ErrorAction SilentlyContinue)
        $installedFiles = @{}
        if (Test-Path -LiteralPath $sandboxDest) {
            foreach ($f in Get-ChildItem -LiteralPath $sandboxDest -File) {
                $installedFiles[$f.Name] = [System.IO.File]::ReadAllBytes($f.FullName)
            }
        }

        return [PSCustomObject]@{
            Output                  = $output
            Error                   = $caught
            Dest                    = $sandboxDest
            InstalledFiles          = $installedFiles
            Shortcuts               = @($recordedShortcuts)
            RestCalls               = @($restCalls)
            DownloadCalls           = @($downloadCalls)
            RemainingTempCount      = $remainingTempItems.Count
            SecurityProtocolDuring  = $tls.During
            SecurityProtocolAfter   = [Net.ServicePointManager]::SecurityProtocol
        }
    } finally {
        if ($held) { $held.Dispose() }
        $env:TEMP = $origTemp
        $env:LOCALAPPDATA = $origLocalAppData
        [Net.ServicePointManager]::SecurityProtocol = $origSecurityProtocol
        if (Test-Path -LiteralPath $sandbox) {
            Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$block = Get-ReadmeInstallerBlock -Path $readmePath
Assert-BlockSafeForOfflineTest -Block $block

$failures = New-Object System.Collections.Generic.List[string]
$passed = 0

function Run-Case {
    param(
        [string]$Name,
        [scriptblock]$Body
    )
    try {
        & $Body
        $script:passed++
        Write-Host "[PASS] $Name"
    } catch {
        $msg = "$Name : $($_.Exception.Message)"
        $script:failures.Add($msg) | Out-Null
        Write-Host "[FAIL] $msg"
    }
}

Run-Case 'Upgrade replaces an existing EXE without leaving a staging file' {
    $fixture = New-ReleaseFixture
    $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture -Upgrade
    if ($res.Error) { throw $res.Error }
    if ($res.InstalledFiles.Count -ne 4 -or
        (Get-Sha256Hex $res.InstalledFiles['OneClickHotspot.exe']) -ne
        (Get-Sha256Hex $fixture.Downloads['OneClickHotspot.exe'])) { throw 'Upgrade failed.' }
}

foreach ($issue in 'missing', 'duplicate') {
    Run-Case "Reject $issue EXE metadata before replacing a previous installation" {
        $fixture = New-ReleaseFixture
        $assets = $fixture.Release.assets
        if ($issue -eq 'missing') {
            $fixture.Release.assets = @($assets | Where-Object { $_.name -ne 'OneClickHotspot.exe' })
        } else {
            $fixture.Release.assets = $assets + @($assets | Where-Object { $_.name -eq 'OneClickHotspot.exe' })
        }
        $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture -Upgrade
        if (!$res.Error -or $res.Shortcuts.Count -or $res.InstalledFiles.Count -ne 1 -or
            [Text.Encoding]::UTF8.GetString($res.InstalledFiles['OneClickHotspot.exe']) -ne 'older version') {
            throw 'Invalid asset metadata was accepted or the previous installation was changed.'
        }
    }
}

# 1. Success path: all four artifacts match .assets[].digest and SHA256SUMS.txt,
#    shortcut points to dest without startup args, temp cleaned up, no startup changes.
Run-Case 'Success installs verified files, saves shortcut, cleans temp, makes no startup changes' {
    $fixture = New-ReleaseFixture -Tag 'v1.3.1'
    $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture
    if ($null -ne $res.Error) {
        throw "Expected success, but threw: $($res.Error.Exception.Message)"
    }
    if ($res.RestCalls.Count -ne 1) {
        throw "Expected 1 release metadata lookup, saw $($res.RestCalls.Count)."
    }
    foreach ($file in @('OneClickHotspot.exe', 'LICENSE', 'THIRD-PARTY-NOTICES.txt', 'SHA256SUMS.txt')) {
        if (-not $res.InstalledFiles.ContainsKey($file)) {
            throw "Expected installed file '$file' in $($res.Dest)."
        }
        $expectedHex = Get-Sha256Hex $fixture.Downloads[$file]
        $actualHex = Get-Sha256Hex $res.InstalledFiles[$file]
        if ($actualHex -ne $expectedHex) {
            throw "Installed content mismatch for '$file'."
        }
    }
    if ($res.Shortcuts.Count -ne 1 -or -not $res.Shortcuts[0].Saved) {
        throw 'Expected exactly one saved Start menu shortcut.'
    }
    if ($res.Shortcuts[0].TargetPath -ne (Join-Path $res.Dest 'OneClickHotspot.exe')) {
        throw "Unexpected shortcut TargetPath: $($res.Shortcuts[0].TargetPath)"
    }
    if ($res.Shortcuts[0].WorkingDirectory -ne $res.Dest) {
        throw "Unexpected shortcut WorkingDirectory: $($res.Shortcuts[0].WorkingDirectory)"
    }
    if ($res.Shortcuts[0].Arguments) {
        throw "Shortcut should not pass startup/tray arguments, saw: $($res.Shortcuts[0].Arguments)"
    }
    if ($res.RemainingTempCount -ne 0) {
        throw "Expected sandbox temp directory to be cleaned up, left $($res.RemainingTempCount) item(s)."
    }
    $text = ($res.Output | Out-String)
    if ($text -notmatch 'v1\.3\.1' -or $text -notmatch [regex]::Escape($res.Dest)) {
        throw "Expected output to report version and install path, got: $text"
    }
}

# 2. Corrupt download: OneClickHotspot.exe bytes corrupted in transit.
Run-Case 'Corrupt download fails before installing or saving shortcut' {
    $fixture = New-ReleaseFixture -Tag 'v1.3.1' -CorruptArtifact 'OneClickHotspot.exe'
    $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture
    if ($null -eq $res.Error) {
        throw 'Expected corrupt download to throw, but installer succeeded.'
    }
    if ($res.InstalledFiles.Count -ne 0) {
        throw 'No files should be installed after a corrupt download.'
    }
    if ($res.Shortcuts.Count -ne 0) {
        throw 'No shortcut should be created after a corrupt download.'
    }
    if ($res.RemainingTempCount -ne 0) {
        throw 'Sandbox temp directory must be cleaned up on failure.'
    }
}

# 3. Mismatched GitHub release asset digest (EXE digest differs even though SHA256SUMS.txt matches).
Run-Case 'Mismatched release asset digest for EXE fails before installing' {
    $fixture = New-ReleaseFixture -Tag 'v1.3.1' -MismatchDigestArtifact 'OneClickHotspot.exe'
    $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture
    if ($null -eq $res.Error) {
        throw 'Expected mismatched EXE asset digest to throw, but installer succeeded.'
    }
    if ($res.InstalledFiles.Count -ne 0) {
        throw 'No files should be installed when asset digest mismatches.'
    }
    if ($res.Shortcuts.Count -ne 0) {
        throw 'No shortcut should be created when asset digest mismatches.'
    }
    if ($res.RemainingTempCount -ne 0) {
        throw 'Sandbox temp directory must be cleaned up on digest mismatch.'
    }
}

# 4. Mismatched GitHub release asset digest for SHA256SUMS.txt itself.
Run-Case 'Mismatched release asset digest for SHA256SUMS.txt fails before installing' {
    $fixture = New-ReleaseFixture -Tag 'v1.3.1' -MismatchDigestArtifact 'SHA256SUMS.txt'
    $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture
    if ($null -eq $res.Error) {
        throw 'Expected mismatched SHA256SUMS.txt asset digest to throw, but installer succeeded.'
    }
    if ($res.InstalledFiles.Count -ne 0) {
        throw 'No files should be installed when SHA256SUMS.txt digest mismatches.'
    }
    if ($res.Shortcuts.Count -ne 0) {
        throw 'No shortcut should be created when SHA256SUMS.txt digest mismatches.'
    }
    if ($res.RemainingTempCount -ne 0) {
        throw 'Sandbox temp directory must be cleaned up on digest mismatch.'
    }
}

# 5. Checksum mismatch inside SHA256SUMS.txt (even though all four .assets[].digest values match).
Run-Case 'Checksum mismatch in SHA256SUMS.txt fails even when asset digests match' {
    $fixture = New-ReleaseFixture -Tag 'v1.3.1' -MismatchChecksumArtifact 'OneClickHotspot.exe'
    $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture
    if ($null -eq $res.Error) {
        throw 'Expected SHA256SUMS.txt checksum mismatch to throw, but installer succeeded.'
    }
    if ($res.InstalledFiles.Count -ne 0) {
        throw 'No files should be installed on SHA256SUMS.txt checksum mismatch.'
    }
    if ($res.Shortcuts.Count -ne 0) {
        throw 'No shortcut should be created on SHA256SUMS.txt checksum mismatch.'
    }
    if ($res.RemainingTempCount -ne 0) {
        throw 'Sandbox temp directory must be cleaned up on checksum mismatch.'
    }
}

function Assert-RolledBack {
    param($Result, [hashtable]$Existing)
    if (-not $Result.Error) { throw 'Expected the install to fail.' }
    if (@($Result.Shortcuts | Where-Object Saved).Count -ne 0) { throw 'A failed install must not save a shortcut.' }
    $staging = @($Result.InstalledFiles.Keys | Where-Object { $_ -match '\.(tmp|bak)$' })
    if ($staging.Count -ne 0) { throw "Staging files were left: $($staging -join ', ')" }
    $names = @($Result.InstalledFiles.Keys | Sort-Object)
    $expected = @($Existing.Keys | Sort-Object)
    if (($names -join '|') -ne ($expected -join '|')) {
        throw "Expected only $($expected -join ', '), found $($names -join ', ')."
    }
    foreach ($name in $Existing.Keys) {
        if ((Get-Sha256Hex $Result.InstalledFiles[$name]) -ne (Get-Sha256Hex $Existing[$name])) {
            throw "$name was not restored byte for byte."
        }
    }
    if ($Result.RemainingTempCount -ne 0) { throw 'Download temp folder was not cleaned up.' }
}

Run-Case 'A later file that cannot be replaced restores every replaced file' {
    $existing = @{
        'OneClickHotspot.exe'     = [Text.Encoding]::UTF8.GetBytes('older exe')
        'LICENSE'                 = [Text.Encoding]::UTF8.GetBytes('older license')
        'THIRD-PARTY-NOTICES.txt' = [Text.Encoding]::UTF8.GetBytes('older notices')
    }
    $res = Invoke-SandboxedInstaller -Block $block -Fixture (New-ReleaseFixture) `
        -Existing $existing -Lock 'THIRD-PARTY-NOTICES.txt'
    Assert-RolledBack $res $existing
}

Run-Case 'A failed install removes files it added and restores the EXE' {
    $existing = @{
        'OneClickHotspot.exe'     = [Text.Encoding]::UTF8.GetBytes('older exe')
        'THIRD-PARTY-NOTICES.txt' = [Text.Encoding]::UTF8.GetBytes('older notices')
    }
    $res = Invoke-SandboxedInstaller -Block $block -Fixture (New-ReleaseFixture) `
        -Existing $existing -Lock 'THIRD-PARTY-NOTICES.txt'
    Assert-RolledBack $res $existing
}

Run-Case 'A shortcut failure rolls back the entire upgrade' {
    $existing = @{ 'OneClickHotspot.exe' = [Text.Encoding]::UTF8.GetBytes('older exe') }
    $res = Invoke-SandboxedInstaller -Block $block -Fixture (New-ReleaseFixture) -Existing $existing -ShortcutFails
    if (-not $res.Error -or $res.Error.Exception.Message -notmatch 'Shortcut creation failed') {
        throw 'The installer did not reach the simulated shortcut failure.'
    }
    Assert-RolledBack $res $existing
}

Run-Case 'Missing framework metadata is reported before contacting GitHub' {
    $res = Invoke-SandboxedInstaller -Block $block -Fixture (New-ReleaseFixture) -MissingFrameworkVersion
    if (-not $res.Error -or $res.Error.Exception.Message -notmatch 'Framework 4.8' -or $res.RestCalls.Count) {
        throw 'Missing framework metadata did not stop the installer cleanly.'
    }
}

Run-Case 'Only an installed or unidentifiable running copy blocks the upgrade' {
    foreach ($kind in 'Installed', 'Unknown', 'Portable') {
        $res = Invoke-SandboxedInstaller -Block $block -Fixture (New-ReleaseFixture) -Upgrade -Running $kind
        if ($kind -eq 'Portable') {
            if ($res.Error) { throw $res.Error }
        } elseif (-not $res.Error -or $res.Error.Exception.Message -notmatch 'Choose Exit' -or
            $res.RestCalls.Count -or $res.Shortcuts.Count) {
            throw "Unexpected running-process check for $kind."
        }
    }
}

Run-Case 'Reject malformed tags before downloading any payload' {
    foreach ($tag in 'V1.3.4', 'v1.3.4-beta', "v1.3.4`n", 'v1.3.4/other') {
        $res = Invoke-SandboxedInstaller -Block $block -Fixture (New-ReleaseFixture -Tag $tag)
        if (-not $res.Error -or $res.Error.Exception.Message -notmatch 'Unexpected release tag' -or
            $res.DownloadCalls.Count -or $res.InstalledFiles.Count) {
            throw 'A malformed tag reached installation.'
        }
    }
}

Run-Case 'Refuses to run in an elevated PowerShell session before downloading or writing files' {
    $fixture = New-ReleaseFixture
    $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture -AsAdmin -Upgrade
    if (-not $res.Error -or $res.Error.Exception.Message -notmatch 'non-administrator') {
        throw "Expected non-administrator refusal, got: $($res.Error)"
    }
    if ($res.RestCalls.Count -ne 0 -or $res.DownloadCalls.Count -ne 0) {
        throw 'Elevated run made network requests before refusing.'
    }
    if ([Text.Encoding]::UTF8.GetString($res.InstalledFiles['OneClickHotspot.exe']) -ne 'older version') {
        throw 'Existing installation changed during elevated refusal.'
    }
}

Run-Case 'Reports a missing GitHub asset digest distinctly before installing' {
    $fixture = New-ReleaseFixture -MissingDigestArtifact 'OneClickHotspot.exe'
    $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture
    if (-not $res.Error -or $res.Error.Exception.Message -notmatch 'no GitHub digest') {
        throw "Expected missing-digest message, got: $($res.Error)"
    }
    if ($res.InstalledFiles.Count -ne 0 -or $res.RemainingTempCount -ne 0) {
        throw 'Files or temp items left after missing digest.'
    }
}

Run-Case 'Reports a clear message when GitHub API rate limit (403/429) is hit' {
    foreach ($code in 403, 429) {
        $fixture = New-ReleaseFixture
        $res = Invoke-SandboxedInstaller -Block $block -Fixture $fixture -RateLimitStatus $code
        if (-not $res.Error -or $res.Error.Exception.Message -notmatch 'rate limit') {
            throw "Expected clear rate-limit message for $code, got: $($res.Error)"
        }
        if ($res.DownloadCalls.Count -ne 0) { throw "Unexpected downloads on $code." }
    }
}

Run-Case 'Adds TLS 1.2 only when needed and restores SecurityProtocol afterward' {
    $fixture = New-ReleaseFixture
    $legacy = Invoke-SandboxedInstaller -Block $block -Fixture $fixture `
        -InitialSecurityProtocol ([Net.SecurityProtocolType]::Tls)
    if ($legacy.Error) { throw $legacy.Error }
    if (-not ($legacy.SecurityProtocolDuring -band [Net.SecurityProtocolType]::Tls12)) {
        throw 'Expected Tls12 to be enabled when starting from Tls.'
    }
    if ($legacy.SecurityProtocolAfter -ne [Net.SecurityProtocolType]::Tls) {
        throw "Expected Tls to be restored, got: $($legacy.SecurityProtocolAfter)"
    }
    $sysDefault = Invoke-SandboxedInstaller -Block $block -Fixture $fixture `
        -InitialSecurityProtocol ([Net.SecurityProtocolType]::SystemDefault)
    if ($sysDefault.Error) { throw $sysDefault.Error }
    if ($sysDefault.SecurityProtocolDuring -ne [Net.SecurityProtocolType]::SystemDefault) {
        throw "Expected SystemDefault to remain untouched, got: $($sysDefault.SecurityProtocolDuring)"
    }
}

Write-Host "Summary: $passed passed, $($failures.Count) failed."
if ($failures.Count -gt 0) {
    exit 1
}
