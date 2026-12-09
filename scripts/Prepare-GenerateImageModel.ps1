$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$folder = Join-Path $root 'runtime/diffusion'
$name = 'stable-diffusion-v1-5-pruned-emaonly-Q4_0.gguf'
$sha256 = 'B8944E9FE0B69B36AE1B5BB0185B3A7B8EF14347FE0FA9AF6C64C4829022261F'
$model = Join-Path $folder $name
if (Test-Path -LiteralPath $model -PathType Leaf) {
    if ((Get-FileHash -LiteralPath $model).Hash -ne $sha256) {
        throw "Unexpected SHA-256 for $name."
    }
    return
}

New-Item -ItemType Directory -Force -Path $folder | Out-Null
$temporary = $model + '.' + [Guid]::NewGuid().ToString('N') + '.partial'
try {
    $url = "https://huggingface.co/second-state/stable-diffusion-v1-5-GGUF/resolve/031b5f5df991f511b3f5fa8fed6d99048ababb69/$name?download=true"
    curl.exe --fail --silent --show-error --location --retry 2 --connect-timeout 30 --speed-limit 4096 --speed-time 45 $url --output $temporary
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $temporary).Hash -ne $sha256) {
        throw "Failed to download and verify $name."
    }
    Move-Item -LiteralPath $temporary -Destination $model
}
finally {
    if (Test-Path -LiteralPath $temporary -PathType Leaf) { Remove-Item -LiteralPath $temporary }
}
