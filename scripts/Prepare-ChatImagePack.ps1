param([string] $CacheDirectory = '')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$CacheDirectory) { $CacheDirectory = Join-Path $root 'artifacts/chat-image-reference' }
$destination = Join-Path $root 'runtime/chat-image'
$weights = @(
    @{
        Name = 'z_image_turbo-Q4_K.gguf'
        Length = 3864250304
        Sha256 = '14b375ab4f226bc5378f68f37e899ef3c2242b8541e61e2bc1aff40976086fbd'
        Attribution = 'Tongyi-MAI Z-Image-Turbo, quantized and published as GGUF by leejet.'
        Source = 'https://huggingface.co/leejet/Z-Image-Turbo-GGUF/blob/c61c0e422dc8b541b7548cf33a4ef8302b0f8085/z_image_turbo-Q4_K.gguf'
    }
    @{
        Name = 'Qwen3-4B-Instruct-2507-Q4_K_M.gguf'
        Length = 2497281120
        Sha256 = '3605803b982cb64aead44f6c1b2ae36e3acdb41d8e46c8a94c6533bc4c67e597'
        Attribution = 'Qwen3-4B-Instruct-2507 by the Qwen team at Alibaba Cloud, quantized and published as GGUF by Unsloth.'
        Source = 'https://huggingface.co/unsloth/Qwen3-4B-Instruct-2507-GGUF/blob/a06e946bb6b655725eafa393f4a9745d460374c9/Qwen3-4B-Instruct-2507-Q4_K_M.gguf'
    }
    @{
        Name = 'ae.safetensors'
        Length = 335304388
        Sha256 = 'afc8e28272cd15db3919bacdb6918ce9c1ed22e96cb12c4d5ed0fba823529e38'
        Attribution = 'FLUX.1 autoencoder by Black Forest Labs, included in the Comfy-Org Z-Image-Turbo repack.'
        Source = 'https://huggingface.co/Comfy-Org/z_image_turbo/blob/6fc90a3b1b653e935a0d175e260736de25b84df5/split_files/vae/ae.safetensors'
    }
)

foreach ($weight in $weights) {
    $source = Join-Path $CacheDirectory $weight.Name
    if (!(Test-Path -LiteralPath $source -PathType Leaf)) {
        throw "Missing $source. Download the pinned file from $($weight.Source)."
    }
    if ((Get-Item -LiteralPath $source).Length -ne $weight.Length -or
        (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $weight.Sha256) {
        throw "Size or SHA-256 verification failed for $source."
    }
}

New-Item -ItemType Directory -Force -Path $destination | Out-Null
foreach ($weight in $weights) {
    $source = Join-Path $CacheDirectory $weight.Name
    $target = Join-Path $destination $weight.Name
    $partial = "$target.$([guid]::NewGuid().ToString('N')).partial"
    try {
        Copy-Item -LiteralPath $source -Destination $partial
        Move-Item -LiteralPath $partial -Destination $target -Force
    }
    finally {
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
    }
}
$license = Join-Path $root 'licenses/SmolVLM-Apache-2.0.txt'
Copy-Item -LiteralPath $license -Destination (Join-Path $destination 'LICENSE-APACHE-2.0') -Force
$notice = @('The Chat Image model weights are licensed under Apache 2.0. See LICENSE-APACHE-2.0.')
foreach ($weight in $weights) {
    $notice += '', $weight.Name, $weight.Attribution, $weight.Source, "SHA-256 $($weight.Sha256)"
}
$notice | Set-Content -LiteralPath (Join-Path $destination 'MODEL-NOTICE.txt') -Encoding utf8
Write-Output $destination
