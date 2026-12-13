# Run the same workloads against another checkout with -Source. No changes to tracked files.
param(
    [string]$Source = (Split-Path -Parent $PSScriptRoot),
    [ValidateRange(3, 101)] [int]$Samples = 9,
    [string]$Cases = '*',
    [switch]$Windows
)
$ErrorActionPreference = 'Stop'
$sourceRoot = (Get-Item -LiteralPath $Source).FullName
$sdk = Join-Path $sourceRoot '.dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $sdk)) { $sdk = 'dotnet' }
$targets = Join-Path $PSScriptRoot 'Measure.targets'
$old = @($env:OCH_SAMPLES, $env:OCH_CASES, $env:OCH_WINDOWS)
Push-Location $sourceRoot
try {
    $env:OCH_SAMPLES = $Samples
    $env:OCH_CASES = $Cases
    $env:OCH_WINDOWS = if ($Windows) { '1' } else { '0' }
    & $sdk test tests -c Release "-p:CustomAfterMicrosoftCommonTargets=$targets" -p:RestoreLockedMode=true --filter 'FullyQualifiedName=Workloads.Measure' --logger 'console;verbosity=detailed'
    if ($LASTEXITCODE -ne 0) { throw 'Benchmark failed.' }
} finally {
    $env:OCH_SAMPLES, $env:OCH_CASES, $env:OCH_WINDOWS = $old
    Pop-Location
}
