$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cache = Join-Path $root 'artifacts/local-voice-pack'
$pack = Join-Path $root 'runtime/local-tts'
$engine = 'sherpa-onnx-v1.13.6-win-x64-shared-MT-Release'
$model = 'kokoro-int8-multi-lang-v1_0'
$engineFiles = @("$engine/bin/sherpa-onnx-offline-tts.exe", "$engine/bin/onnxruntime.dll",
    "$engine/bin/onnxruntime_providers_shared.dll")
$modelFiles = @("$model/model.int8.onnx", "$model/voices.bin", "$model/tokens.txt", "$model/espeak-ng-data", "$model/LICENSE")
$required = @($engineFiles + $modelFiles)
if (@($required | Where-Object { !(Test-Path -LiteralPath (Join-Path $pack $_)) }).Count -eq 0) {
    return
}

New-Item -ItemType Directory -Force -Path $cache | Out-Null
New-Item -ItemType Directory -Force -Path $pack | Out-Null

function Read-VoiceArchive([string] $Tag, [string] $Name, [string] $Hash) {
    $archive = Join-Path $cache $Name
    if (!(Test-Path -LiteralPath $archive)) {
        $temporary = "$archive.partial"
        $url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/$Tag/$Name"
        curl.exe --fail --silent --show-error --location --retry 2 --max-time 240 $url --output $temporary
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $temporary).Hash -ne $Hash) {
            throw "Failed to download and verify $Name."
        }
        Move-Item -LiteralPath $temporary -Destination $archive
    }
    if ((Get-FileHash -LiteralPath $archive).Hash -ne $Hash) {
        throw "Unexpected SHA-256 for $Name."
    }
    return $archive
}

$engineArchive = Read-VoiceArchive 'v1.13.6' "$engine.tar.bz2" '4a296ee44c0997ab9fd4d30d7196446ab77e0ef34f0ce66b5e01b3339fce4613'
$modelArchive = Read-VoiceArchive 'tts-models' "$model.tar.bz2" '72c347230107ef8a31098ec4d468a605244beef5f1ed00db97efa13518800653'
tar.exe -xf $engineArchive -C $pack @engineFiles
if ($LASTEXITCODE -ne 0) { throw 'Could not extract the local speech worker.' }
tar.exe -xf $modelArchive -C $pack @modelFiles
if ($LASTEXITCODE -ne 0) { throw 'Could not extract the local speech model.' }
foreach ($item in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $pack $item))) { throw "The local voice pack is missing $item." }
}
