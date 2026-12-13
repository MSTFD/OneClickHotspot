param([switch]$Test, [string]$UsePrebuilt)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path $PSScriptRoot -Parent
$targetDir = Join-Path $PSScriptRoot 'target'
$targets = [ordered]@{
    x64 = 'x86_64-pc-windows-msvc'
    x86 = 'i686-pc-windows-msvc'
    arm64 = 'aarch64-pc-windows-msvc'
}

function Set-Arm64BuildEnvironment {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $installation = & $vswhere -latest -products '*' -requiresAny `
        -requires Microsoft.VisualStudio.Component.VC.Tools.ARM64 `
        -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $installation) { throw 'Install Visual Studio C++ Build Tools.' }
    $msvc = Get-ChildItem -LiteralPath (Join-Path $installation 'VC\Tools\MSVC') -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+' } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    $sdk = Get-ChildItem -LiteralPath (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Lib') -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+' } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if (-not $msvc -or -not $sdk) { throw 'Install MSVC and the Windows SDK.' }

    $linkers = @('Hostx64\arm64\link.exe', 'Hostx64\x64\link.exe')
    if ($armHost) { $linkers = @('Hostarm64\arm64\link.exe') + $linkers }
    $linker = $linkers | ForEach-Object { Join-Path $msvc.FullName "bin\$_" } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (-not $linker) { throw 'No MSVC linker was found for ARM64.' }
    $env:CARGO_TARGET_AARCH64_PC_WINDOWS_MSVC_LINKER = $linker
    $armLibraries = Join-Path $msvc.FullName 'lib\arm64'
    if (-not (Test-Path -LiteralPath (Join-Path $armLibraries 'libcmt.lib'))) {
        $armLibraries = Join-Path $repository '.rust\msvc-arm64'
        if (-not (Test-Path -LiteralPath (Join-Path $armLibraries 'libcmt.lib'))) {
            throw 'Install MSVC ARM64 libraries, or run native\prepare-arm64.ps1 for a local copy.'
        }
    }
    $um = Join-Path $sdk.FullName 'um\arm64'
    $ucrt = Join-Path $sdk.FullName 'ucrt\arm64'
    foreach ($folder in @($um, $ucrt)) {
        if (-not (Test-Path -LiteralPath $folder -PathType Container)) {
            throw "Missing Windows SDK ARM64 libraries in $folder"
        }
    }
    $env:LIB = "$armLibraries;$um;$ucrt"
}

$resources = [ordered]@{}
if ($UsePrebuilt) {
    # Resolve relative paths in the caller's working directory. No Rust or VS dependency.
    $root = (Resolve-Path -LiteralPath $UsePrebuilt).Path
    foreach ($arch in $targets.Keys) {
        $resources["native.$arch.dll.gz"] = Join-Path $root "$arch\hotspot_core.dll"
    }
    $resources['THIRD-PARTY-NOTICES.txt.gz'] = Join-Path $root 'THIRD-PARTY-NOTICES.txt'
} else {
    $localCargo = Join-Path $repository '.rust\cargo\bin\cargo.exe'
    if (Test-Path -LiteralPath $localCargo) {
        $env:CARGO_HOME = Join-Path $repository '.rust\cargo'
        $env:RUSTUP_HOME = Join-Path $repository '.rust\rustup'
        $env:PATH = (Split-Path $localCargo -Parent) + ';' + $env:PATH
        $cargo = $localCargo
    } else {
        $cargo = 'cargo'
    }
    $env:CARGO_TARGET_DIR = $targetDir
    # Keep developer paths out of panic locations in the distributed DLLs.
    $cargoRoot = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
    # The host resolves exports dynamically. No import library or .exp file is consumed.
    $env:CARGO_ENCODED_RUSTFLAGS = @('-C','target-feature=+crt-static','-C','link-arg=/NOLOGO',
        '-C','link-arg=/NOIMPLIB','-C','link-arg=/NOEXP',
        '-C','link-arg=/Brepro', "--remap-path-prefix=$repository=/source",
        "--remap-path-prefix=$cargoRoot=/cargo") -join [char]31
    $armHost = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -eq 'Arm64'
    $originalLib = $env:LIB
    $originalLinker = $env:CARGO_TARGET_AARCH64_PC_WINDOWS_MSVC_LINKER
    Push-Location $PSScriptRoot
    try {
        foreach ($arch in $targets.Keys) {
            $target = $targets[$arch]
            if ($arch -eq 'arm64' -and -not $originalLinker) { Set-Arm64BuildEnvironment }
            & $cargo build --release --locked --target $target
            if ($LASTEXITCODE -ne 0) { throw "Rust build failed for $target" }
            $resources["native.$arch.dll.gz"] = Join-Path $targetDir "$target\release\hotspot_core.dll"
        }
        if ($Test) {
            if (-not $armHost) { $env:LIB = $originalLib }
            $testTarget = if ($armHost) { $targets.arm64 } else { $targets.x64 }
            & $cargo test --release --locked --target $testTarget
            if ($LASTEXITCODE -ne 0) { throw 'Rust tests failed' }
        }
    } finally {
        $env:LIB = $originalLib
        $env:CARGO_TARGET_AARCH64_PC_WINDOWS_MSVC_LINKER = $originalLinker
        Pop-Location
    }
    $resources['THIRD-PARTY-NOTICES.txt.gz'] = Join-Path $repository 'docs\THIRD-PARTY-NOTICES.txt'
}

foreach ($path in $resources.Values) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing native input: $path" }
    if ((Get-Item -LiteralPath $path).Length -eq 0) { throw "Empty native input: $path" }
}
if ($UsePrebuilt) {
    # A valid signature alone cannot detect two files swapped in the signing archive.
    $machines = @{ x64 = 0x8664; x86 = 0x014c; arm64 = 0xaa64 }
    foreach ($arch in $targets.Keys) {
        $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($resources["native.$arch.dll.gz"]))
        try {
            if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Missing DOS header for $arch" }
            $reader.BaseStream.Position = 0x3c
            $reader.BaseStream.Position = $reader.ReadUInt32()
            if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne $machines[$arch]) {
                throw "Unexpected native DLL architecture for $arch"
            }
        } finally { $reader.Dispose() }
    }
}
$embedded = Join-Path $targetDir 'embedded'
New-Item -ItemType Directory -Path $embedded -Force | Out-Null
$manifest = foreach ($name in $resources.Keys) {
    $inputFile = [IO.File]::OpenRead($resources[$name])
    try {
        if ($name -match '^native\.(x64|x86|arm64)\.dll\.gz$') {
            $arch = $Matches[1]
            $digest = (Get-FileHash -InputStream $inputFile -Algorithm SHA256).Hash.ToUpperInvariant()
            "$arch=$($digest):$($inputFile.Length)"
            $inputFile.Position = 0
        }
        $outputFile = [IO.File]::Create((Join-Path $embedded $name))
        try {
            $gzip = [IO.Compression.GZipStream]::new($outputFile, [IO.Compression.CompressionLevel]::Optimal)
            try { $inputFile.CopyTo($gzip) } finally { $gzip.Dispose() }
        } finally { $outputFile.Dispose() }
    } finally { $inputFile.Dispose() }
}
Set-Content -LiteralPath (Join-Path $embedded 'native.manifest') -Value $manifest -Encoding Ascii
