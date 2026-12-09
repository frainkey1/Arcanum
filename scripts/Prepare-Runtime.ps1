param([switch] $IncludeReferenceModel)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root 'artifacts/turn1/assets'
New-Item -ItemType Directory -Force -Path $assets | Out-Null
$release = 'https://github.com/ggml-org/llama.cpp/releases/download/b12977'
$modelName = 'qwen2.5-0.5b-instruct-q4_k_m.gguf'
$modelId = 'Qwen/Qwen2.5-0.5B-Instruct-GGUF'
$packages = @(
    @{ Name = 'llama-b12977-bin-win-cpu-x64.zip'; Target = 'cpu'; Hash = '1C61E1B217253870CD32B1F8B066C8D9873776B30A3F26720F33468361DD78F8' },
    @{ Name = 'llama-b12977-bin-win-vulkan-x64.zip'; Target = 'vulkan'; Hash = '7EB25D19B6279242EADCD6BCA45A1FFB2660B7DE7FE074014AE6E2DC739C511F' }
)

function Get-VerifiedAsset([string] $Name, [string] $Url, [string] $Hash) {
    $asset = Join-Path $assets $Name
    if (!(Test-Path -LiteralPath $asset)) {
        $stage = "$asset.partial"
        curl.exe --fail --silent --show-error --location --retry 2 --max-time 300 $Url -o $stage
        if ($LASTEXITCODE -ne 0) { throw "Download failed for $Name." }
        if ((Get-FileHash -LiteralPath $stage).Hash -ne $Hash) { throw "Unexpected SHA-256 for $Name." }
        Move-Item -LiteralPath $stage -Destination $asset
    }
    if ((Get-FileHash -LiteralPath $asset).Hash -ne $Hash) { throw "Unexpected SHA-256 for $Name." }
    return $asset
}

foreach ($package in $packages) {
    $archive = Get-VerifiedAsset $package.Name "$release/$($package.Name)" $package.Hash
    $destination = Join-Path $root "runtime/$($package.Target)"
    $server = Join-Path $destination 'llama-server.exe'
    $quantizerMissing = $package.Target -eq 'cpu' -and !(Test-Path -LiteralPath (Join-Path $destination 'llama-quantize.exe'))
    if (!(Test-Path -LiteralPath $server) -or $quantizerMissing) {
        Expand-Archive -LiteralPath $archive -DestinationPath $destination -Force
    }
    if (!(Test-Path -LiteralPath $server)) { throw "Missing llama-server.exe in $destination." }
    $version = & $server --version 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -or $version -notmatch 'build 12977') {
        throw "The $($package.Target) worker did not report build 12977."
    }
    Write-Output "$($package.Target): $($package.Name) verified, worker build 12977."
}

if ($IncludeReferenceModel) {
    Get-VerifiedAsset $modelName "https://huggingface.co/$modelId/resolve/main/$modelName" '74A4DA8C9FDBCD15BD1F6D01D621410D31C6FC00986F5EB687824E7B93D7A9DB'
}
