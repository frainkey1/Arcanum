param(
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')][string] $Version
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Set-BuildEnvironment.ps1')
foreach ($backend in 'cpu', 'vulkan') {
    if (!(Test-Path -LiteralPath (Join-Path $root "runtime/$backend/llama-server.exe"))) {
        throw "The $backend worker is missing. Run scripts/Prepare-Runtime.ps1 first."
    }
}
if (!(Test-Path -LiteralPath (Join-Path $root 'runtime/cpu/llama-quantize.exe'))) {
    throw 'The GGUF quantizer is missing. Run scripts/Prepare-Runtime.ps1 first.'
}
& (Join-Path $PSScriptRoot 'Prepare-BrowserExtensions.ps1')
& (Join-Path $PSScriptRoot 'Prepare-LocalVoicePack.ps1')
& (Join-Path $PSScriptRoot 'Prepare-GenerateImageModel.ps1')
$target = Join-Path $root ('artifacts/publish/' + [guid]::NewGuid().ToString('N'))

function Assert-NoProfileData([string] $folder) {
    $profileFile = Get-ChildItem -LiteralPath $folder -Recurse -Force | Where-Object {
        $_.Name -in @('.arcanum', 'preferences.json', 'profile-photo.png', 'model-library.json') -or
        $_.Name -like 'chats.sqlite3*'
    } | Select-Object -First 1
    if ($profileFile) { throw 'Publish output contains local Arcanum profile data.' }
}

Push-Location $root
try {
    $versionArgs = @()
    if ($Version) { $versionArgs = @("-p:Version=$Version") }
    $appDirectory = Join-Path $target 'app'
    dotnet publish src/Desktop/Arcanum.Desktop.csproj -c $Configuration -r win-x64 --self-contained true -o $appDirectory -m:1 -p:ArcanumPortableLayout=true @versionArgs
    if ($LASTEXITCODE -ne 0) { throw 'Arcanum publish failed.' }
    Move-Item -LiteralPath (Join-Path $appDirectory 'Arcanum.exe') -Destination $target
    Copy-Item -LiteralPath (Join-Path $root 'licenses') -Destination $target -Recurse
    Assert-NoProfileData $target
    if ($Version) {
        $updateDirectory = $target + '-update'
        New-Item -ItemType Directory -Path $updateDirectory | Out-Null
        $updateZip = Join-Path $updateDirectory 'Arcanum-win-x64-app.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($target, $updateZip, [IO.Compression.CompressionLevel]::Optimal, $false)
        Write-Output $updateZip
    }
    foreach ($backend in 'cpu', 'vulkan') {
        $source = Join-Path $root "runtime/$backend"
        $destination = Join-Path $target "runtime/$backend"
        New-Item -ItemType Directory -Force -Path $destination | Out-Null
        Get-ChildItem -LiteralPath $source -File |
            Where-Object { $_.Extension -eq '.dll' -or $_.Name -eq 'llama-server.exe' -or
                ($backend -eq 'cpu' -and $_.Name -eq 'llama-quantize.exe') -or $_.Name -like 'LICENSE*' } |
            Copy-Item -Destination $destination
    }
    Copy-Item -LiteralPath (Join-Path $root 'runtime/extensions') -Destination (Join-Path $target 'runtime') -Recurse
    foreach ($pack in 'speech', 'vision', 'diffusion', 'chat-image', 'local-tts') {
        $folder = Join-Path $root "runtime/$pack"
        if (Test-Path -LiteralPath $folder -PathType Container) {
            Copy-Item -LiteralPath $folder -Destination (Join-Path $target 'runtime') -Recurse
        }
    }
    Assert-NoProfileData $target
    Write-Output (Join-Path $target 'Arcanum.exe')
}
finally {
    Pop-Location
}
