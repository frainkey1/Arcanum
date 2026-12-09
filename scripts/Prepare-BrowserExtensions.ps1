$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$destination = Join-Path $root 'runtime/extensions'
New-Item -ItemType Directory -Force -Path $destination | Out-Null

$packages = @(
    @{
        Name = 'duckduckgo-2026.12.4.zip'
        Url = 'https://github.com/duckduckgo/duckduckgo-privacy-extension/releases/download/2026.12.4/chrome-release-20261204_101606.zip'
        Hash = 'CAC225CE6D1F89F7E43AA49FD7D46D192B1C6D77DFA4D4BAA5C3702E3A8665F6'
    },
    @{
        Name = 'ubol-2026.1204.2038.zip'
        Url = 'https://github.com/uBlockOrigin/uBOL-home/releases/download/2026.1204.2038/uBOLite_2026.1204.2038.chromium.zip'
        Hash = 'D50802F5EBBCD4B3A7D346F1E062E000DB2BCF0557D9A314594383419D6038D4'
    }
)

foreach ($package in $packages) {
    $file = Join-Path $destination $package.Name
    if ((Test-Path -LiteralPath $file) -and (Get-FileHash -LiteralPath $file).Hash -eq $package.Hash) {
        continue
    }
    $partial = "$file.partial"
    try {
        Invoke-WebRequest -Uri $package.Url -UseBasicParsing -OutFile $partial -TimeoutSec 60
        if ((Get-FileHash -LiteralPath $partial).Hash -ne $package.Hash) {
            throw "Unexpected SHA-256 for $($package.Name)."
        }
        Move-Item -LiteralPath $partial -Destination $file -Force
    }
    finally {
        if (Test-Path -LiteralPath $partial) {
            Remove-Item -LiteralPath $partial
        }
    }
}
