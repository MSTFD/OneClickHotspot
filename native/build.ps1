param([switch]$Test)
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$localCargo = Join-Path $repository '.rust\cargo\bin\cargo.exe'
if (Test-Path -LiteralPath $localCargo) {
    $env:CARGO_HOME = Join-Path $repository '.rust\cargo'
    $env:RUSTUP_HOME = Join-Path $repository '.rust\rustup'
    $env:PATH = (Split-Path $localCargo -Parent) + ';' + $env:PATH
    $cargo = $localCargo
} else {
    $cargo = 'cargo'
}
$env:CARGO_TARGET_DIR = Join-Path $PSScriptRoot 'target'
# Keep developer paths out of panic locations in the distributed DLLs.
$cargoRoot = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
$env:CARGO_ENCODED_RUSTFLAGS = @('-C','target-feature=+crt-static','-C','link-arg=/NOLOGO',
    "--remap-path-prefix=$repository=/source", "--remap-path-prefix=$cargoRoot=/cargo") -join [char]31
$originalLib = $env:LIB
Push-Location $PSScriptRoot
try {
    foreach ($target in @('x86_64-pc-windows-msvc', 'i686-pc-windows-msvc', 'aarch64-pc-windows-msvc')) {
        # Some Build Tools installations have ARM64 libraries but no ARM64 compiler
        # directory for rustc's discovery. The x64 MSVC linker can target ARM64 too.
        if ($target -eq 'aarch64-pc-windows-msvc' -and -not $env:CARGO_TARGET_AARCH64_PC_WINDOWS_MSVC_LINKER) {
            $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
            $installation = & $vswhere -latest -products '*' -property installationPath
            $msvc = Get-ChildItem -LiteralPath (Join-Path $installation 'VC\Tools\MSVC') -Directory |
                Sort-Object Name -Descending | Select-Object -First 1
            $sdk = Get-ChildItem -LiteralPath (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Lib') -Directory |
                Sort-Object Name -Descending | Select-Object -First 1
            $env:CARGO_TARGET_AARCH64_PC_WINDOWS_MSVC_LINKER = Join-Path $msvc.FullName 'bin\Hostx64\x64\link.exe'
            $armLibraries = Join-Path $msvc.FullName 'lib\arm64'
            if (-not (Test-Path -LiteralPath (Join-Path $armLibraries 'libcmt.lib'))) {
                $armLibraries = Join-Path $repository '.rust\msvc-arm64'
                if (-not (Test-Path -LiteralPath (Join-Path $armLibraries 'libcmt.lib'))) {
                    throw 'Install MSVC ARM64 libraries, or run native\prepare-arm64.ps1 for a local copy.'
                }
            }
            $env:LIB = $armLibraries + ';' +
                (Join-Path $sdk.FullName 'um\arm64') + ';' + (Join-Path $sdk.FullName 'ucrt\arm64')
        }
        & $cargo build --release --locked --target $target
        if ($LASTEXITCODE -ne 0) { throw "Rust build failed for $target" }
    }
    if ($Test) {
        # Let rustc discover the host libraries again after cross-compilation.
        $env:LIB = $originalLib
        & $cargo test --release --locked --target x86_64-pc-windows-msvc
        if ($LASTEXITCODE -ne 0) { throw 'Rust tests failed' }
    }
    # Standard gzip resources keep the portable EXE small. No executable packer.
    $embedded = Join-Path $env:CARGO_TARGET_DIR 'embedded'
    New-Item -ItemType Directory -Path $embedded -Force | Out-Null
    $resources = @{
        'native.x64.dll.gz' = Join-Path $env:CARGO_TARGET_DIR 'x86_64-pc-windows-msvc\release\hotspot_core.dll'
        'native.x86.dll.gz' = Join-Path $env:CARGO_TARGET_DIR 'i686-pc-windows-msvc\release\hotspot_core.dll'
        'native.arm64.dll.gz' = Join-Path $env:CARGO_TARGET_DIR 'aarch64-pc-windows-msvc\release\hotspot_core.dll'
        'THIRD-PARTY-NOTICES.txt.gz' = Join-Path $repository 'docs\THIRD-PARTY-NOTICES.txt'
    }
    foreach ($name in $resources.Keys) {
        $inputFile = [IO.File]::OpenRead($resources[$name])
        try {
            $outputFile = [IO.File]::Create((Join-Path $embedded $name))
            try {
                $gzip = [IO.Compression.GZipStream]::new($outputFile, [IO.Compression.CompressionLevel]::Optimal)
                try { $inputFile.CopyTo($gzip) } finally { $gzip.Dispose() }
            } finally { $outputFile.Dispose() }
        } finally { $inputFile.Dispose() }
    }
} finally {
    $env:LIB = $originalLib
    Pop-Location
}
