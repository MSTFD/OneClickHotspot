# Usage: ./build.ps1 [build|test]
# Build writes a standalone, unsigned OneClickHotspot.exe to out\ and the repo root, and the
# third-party notices next to it in out\.
param([ValidateSet('build', 'test')] [string]$Task = 'test', [switch]$SkipRustBuild)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$dotnet = Join-Path $PSScriptRoot '.dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) {
    $dotnet = 'dotnet'
}

if ($Task -eq 'test') {
    & powershell -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot\tests\InstallerTests.ps1"
    if ($LASTEXITCODE -ne 0) { throw 'Installer checks failed' }
    & powershell -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot\native\build.ps1" -Test
    if ($LASTEXITCODE -ne 0) { throw 'Native core checks failed' }
    # Real hardware checks are opt-in via a separate, explicitly filtered dotnet test.
    & $dotnet test "$PSScriptRoot\tests" -c Release --filter 'FullyQualifiedName!~HardwareTests'
    if ($LASTEXITCODE -ne 0) {
        throw "Tests failed with exit code $LASTEXITCODE"
    }
}
else {
    $arguments = @('build', "$PSScriptRoot\src", '-c', 'Release')
    # The test build used unsigned resources. Always recompile after staging signed DLLs.
    if ($SkipRustBuild) { $arguments += @('-p:SkipRustBuild=true', '--no-incremental') }
    & $dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed with exit code $LASTEXITCODE"
    }
    $exe = Join-Path $PSScriptRoot 'src\bin\Release\net48\OneClickHotspot.exe'
    $out = Join-Path $PSScriptRoot 'out'
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    Copy-Item -LiteralPath $exe -Destination (Join-Path $out 'OneClickHotspot.exe') -Force
    Copy-Item -LiteralPath $exe -Destination (Join-Path $PSScriptRoot 'OneClickHotspot.exe') -Force
    $notices = Join-Path $PSScriptRoot 'docs\THIRD-PARTY-NOTICES.txt'
    Copy-Item -LiteralPath $notices -Destination $out -Force
    Write-Output "Ready: $out\OneClickHotspot.exe"
}
