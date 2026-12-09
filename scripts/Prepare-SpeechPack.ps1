param([switch] $Multilingual)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$version = 'v1.8.2'
$cache = Join-Path $root 'artifacts/pass5-speech'
$destination = Join-Path $root "runtime/speech/$version"
$modelRevision = '5359861c739e955e79d9a303bcbc70fb988958b1'
New-Item -ItemType Directory -Force -Path $cache, $destination | Out-Null

function Get-VerifiedDownload([string] $Uri, [string] $Name, [string] $Sha256) {
    $path = Join-Path $cache $Name
    if ((Test-Path -LiteralPath $path) -and ((Get-FileHash -LiteralPath $path).Hash -eq $Sha256)) {
        return $path
    }

    $partial = Join-Path $cache ("$Name." + [guid]::NewGuid().ToString('N') + '.partial')
    try {
        Invoke-WebRequest -Uri $Uri -OutFile $partial
        if ((Get-FileHash -LiteralPath $partial).Hash -ne $Sha256) {
            throw "The downloaded file failed SHA-256 verification: $Name"
        }
        Move-Item -LiteralPath $partial -Destination $path -Force
        return $path
    }
    finally {
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
    }
}

$archive = Get-VerifiedDownload "https://github.com/ggml-org/whisper.cpp/releases/download/$version/whisper-bin-x64.zip" 'whisper-bin-x64.zip' 'B1514EBC099765E39FA37EB780B92A140A94C86BB0B3B3D98226B38825979732'
$english = Get-VerifiedDownload "https://huggingface.co/ggerganov/whisper.cpp/resolve/$modelRevision/ggml-base.en.bin" 'ggml-base.en.bin' 'A03779C86DF3323075F5E796CB2CE5029F00EC8869EEE3FDFB897AFE36C6D002'
$worker = Join-Path $cache 'worker'
Expand-Archive -LiteralPath $archive -DestinationPath $worker -Force
foreach ($filename in 'whisper-cli.exe', 'whisper.dll', 'ggml-base.dll', 'ggml-cpu.dll', 'ggml.dll') {
    Copy-Item -LiteralPath (Join-Path $worker "Release/$filename") -Destination $destination -Force
}
Copy-Item -LiteralPath $english -Destination $destination -Force
$workerLicense = Get-VerifiedDownload "https://raw.githubusercontent.com/ggml-org/whisper.cpp/$version/LICENSE" 'LICENSE-whisper.cpp.txt' 'E562A2DDFAF8280537795AC5ECD34E3012B6582A147EF69BA6A6A5C08C84757D'
$modelLicense = Get-VerifiedDownload 'https://raw.githubusercontent.com/openai/whisper/v20250625/LICENSE' 'LICENSE-whisper-model.txt' 'B5D65A59060E68C4FF940E1EDDFA6F94B2D68FDF58ED7F4DD57721C997E35E9D'
Copy-Item -LiteralPath $workerLicense, $modelLicense -Destination $destination -Force

if ($Multilingual) {
    $model = Get-VerifiedDownload "https://huggingface.co/ggerganov/whisper.cpp/resolve/$modelRevision/ggml-base.bin" 'ggml-base.bin' '60ED5BC3DD14EEA856493D334349B405782DDCAF0028D4B5DF4088345FBA2EFE'
    Copy-Item -LiteralPath $model -Destination $destination -Force
}
Write-Output $destination

