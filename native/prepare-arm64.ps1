# Optional local build dependency when Visual Studio lacks ARM64 CRT libraries.
# Payload and SHA-256 come from Microsoft's Visual Studio 18.4.1 package catalog.
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (Test-Path -LiteralPath $vswhere) {
    $installation = & $vswhere -latest -products '*' -requiresAny `
        -requires Microsoft.VisualStudio.Component.VC.Tools.ARM64 `
        -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if ($installation) {
        $version = Get-ChildItem -LiteralPath (Join-Path $installation 'VC\Tools\MSVC') -Directory |
            Where-Object { $_.Name -match '^\d+\.\d+' } |
            Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
        if ($version -and ([version]$version.Name).ToString(2) -ne '14.50') {
            Write-Warning ("MSVC $($version.Name) differs from the bundled ARM64 CRT 14.50. " +
                "Install the matching official ARM64 component in Visual Studio Installer to avoid CRT ABI skew.")
        }
    }
}
$folder = Join-Path $repository '.rust\msvc-arm64'
New-Item -ItemType Directory -Path $folder -Force | Out-Null
$archive = Join-Path $folder 'crt.vsix'
$hash = 'e0bfc64d582e38b1ba5c21a54ce5b70c079e906cd6387923bd84c7f1cec82125'
$url = 'https://download.visualstudio.microsoft.com/download/pr/be23510c-7b15-4b16-9921-938d10e17992/' +
    $hash + '/Microsoft.VC.14.50.18.0.CRT.ARM64.Desktop.base.vsix'
if (-not (Test-Path -LiteralPath $archive)) {
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $hash) {
    throw 'Microsoft ARM64 library archive checksum mismatch'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    foreach ($entry in $zip.Entries) {
        if ($entry.FullName.Replace('\', '/') -match '/lib/arm64/[^/]+\.(lib|pdb)$') {
            $destination = Join-Path $folder ([IO.Path]::GetFileName($entry.FullName))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destination, $true)
        }
    }
} finally { $zip.Dispose() }
if (-not (Test-Path -LiteralPath (Join-Path $folder 'libcmt.lib'))) {
    throw 'The ARM64 CRT archive did not contain libcmt.lib'
}
Write-Output "ARM64 build libraries ready in $folder"
