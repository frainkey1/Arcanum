param(
    [string] $Model,
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Debug',
    [switch] $SkipIsolation
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Set-BuildEnvironment.ps1')
if (!$Model) { $Model = Join-Path $root 'artifacts/turn1/assets/qwen2.5-0.5b-instruct-q4_k_m.gguf' }
$Model = (Resolve-Path -LiteralPath $Model).Path
$runtime = Join-Path $root 'runtime'
$checks = Join-Path $root "tests/Arcanum.Checks/bin/$Configuration/net10.0-windows/Arcanum.Checks.exe"
if (!(Test-Path -LiteralPath $checks)) { throw 'Run scripts/Build.ps1 first.' }
$scratch = Join-Path $root 'artifacts/turn1'
New-Item -ItemType Directory -Force -Path $scratch | Out-Null

& $checks --hardware $runtime $Model
if ($LASTEXITCODE -ne 0) { throw 'Real CPU/Vulkan verification failed.' }

& $checks --desktop $runtime $Model $scratch
if ($LASTEXITCODE -ne 0) { throw 'WPF chat verification failed.' }

$pidFile = Join-Path $scratch "$([guid]::NewGuid().ToString('N')).worker.pid"
$arguments = @('--worker-lifetime', ('"{0}"' -f $runtime), ('"{0}"' -f $Model), ('"{0}"' -f $pidFile))
$hostProcess = Start-Process -FilePath $checks -ArgumentList $arguments -WindowStyle Hidden -PassThru
try {
    $end = [DateTimeOffset]::UtcNow.AddSeconds(90)
    while (!(Test-Path -LiteralPath $pidFile) -and [DateTimeOffset]::UtcNow -lt $end -and !$hostProcess.HasExited) {
        Start-Sleep -Milliseconds 125
    }
    if (!(Test-Path -LiteralPath $pidFile)) { throw 'Worker host did not checkpoint a live reply.' }
    $workerId = [int](Get-Content -LiteralPath $pidFile -Raw)
    $workerProcess = Get-Process -Id $workerId -ErrorAction Stop
    if ($workerProcess.ProcessName -ne 'llama-server') { throw 'Worker process identity changed.' }
    $hostProcess.Kill()
    if (!$workerProcess.WaitForExit(5000)) {
        $workerProcess.Kill()
        throw 'The worker remained alive after the host was force-closed.'
    }
    Write-Output 'Force-close check passed: Windows cleaned up the owned worker.'
    & $checks --recover-worker-lifetime $pidFile
    if ($LASTEXITCODE -ne 0) { throw 'Force-close recovery verification failed.' }
}
finally {
    if (!$hostProcess.HasExited) { $hostProcess.Kill() }
    if (Test-Path -LiteralPath $pidFile) { Remove-Item -LiteralPath $pidFile }
}

if (!$SkipIsolation) {
    & $checks --isolation $scratch
    if ($LASTEXITCODE -ne 0) { throw 'OS tool isolation verification failed.' }
}
