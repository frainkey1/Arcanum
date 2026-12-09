param([Parameter(Mandatory = $true)][string] $Archive)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$archivePath = (Resolve-Path -LiteralPath $Archive).Path
$expectedHash = '0b856088d958a88bc0abcd974b2a2e018c1967cd0414fecd4107e2af6e3156ee'
if ((Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash -ne $expectedHash) {
    throw 'The archive does not match the pinned stable-diffusion.cpp Windows Vulkan release.'
}

$destination = Join-Path $root 'runtime/diffusion'
New-Item -ItemType Directory -Force -Path $destination | Out-Null
$zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    foreach ($entry in $zip.Entries) {
        if ($entry.Name -eq $entry.FullName -and
            ($entry.Name -eq 'sd-cli.exe' -or [IO.Path]::GetExtension($entry.Name) -in '.dll', '.txt')) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $destination $entry.Name), $true)
        }
    }
}
finally {
    $zip.Dispose()
}
@"
stable-diffusion.cpp master-1202-825c96f, Windows x64 Vulkan.
Release: https://github.com/leejet/stable-diffusion.cpp/releases/tag/master-1202-825c96f
Archive SHA-256: $expectedHash
The archive's component licenses are included beside the executable and DLLs.
"@ | Set-Content -LiteralPath (Join-Path $destination 'NOTICE.txt') -Encoding utf8
Write-Output $destination
