param([string] $CacheDirectory = '')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$CacheDirectory) { $CacheDirectory = Join-Path $root 'artifacts/pass5-reference/vision' }
$destination = Join-Path $root 'runtime/vision'
$revision = 'b9e4379657e1450d04d02eec8e345667265b0a00'
$base = "https://huggingface.co/ggml-org/SmolVLM-256M-Instruct-GGUF/resolve/$revision"
$files = [ordered]@{
    'SmolVLM-256M-Instruct-Q8_0.gguf' = '2a31195d3769c0b0fd0a4906201666108834848db768af11de1d2cef7cd35e65'
    'mmproj-SmolVLM-256M-Instruct-Q8_0.gguf' = '7e943f7c53f0382a6fc41b6ee0c2def63ba4fded9ab8ed039cc9e2ab905e0edd'
}
New-Item -ItemType Directory -Force -Path $CacheDirectory, $destination | Out-Null
foreach ($name in $files.Keys) {
    $source = Join-Path $CacheDirectory $name
    if (!(Test-Path -LiteralPath $source -PathType Leaf) -or (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $files[$name]) {
        $partial = "$source.partial"
        curl.exe --fail --location --silent --show-error --retry 2 --max-time 240 --output $partial "$base/${name}?download=true"
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ne $files[$name]) {
            throw "Download or SHA-256 verification failed for $name."
        }
        Move-Item -LiteralPath $partial -Destination $source -Force
    }
    Copy-Item -LiteralPath $source -Destination (Join-Path $destination $name) -Force
}
$license = Join-Path $destination 'LICENSE-APACHE-2.0'
Copy-Item -LiteralPath (Join-Path $root 'licenses/SmolVLM-Apache-2.0.txt') -Destination $license -Force
@"
SmolVLM-256M-Instruct by Hugging Face
GGUF model and projector published by ggml-org at revision $revision
https://huggingface.co/ggml-org/SmolVLM-256M-Instruct-GGUF/tree/$revision
Licensed under Apache 2.0.
"@ | Set-Content -LiteralPath (Join-Path $destination 'MODEL-NOTICE.txt') -Encoding utf8
Write-Output $destination
