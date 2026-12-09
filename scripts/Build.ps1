param([ValidateSet('Debug', 'Release')][string] $Configuration = 'Debug')

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Set-BuildEnvironment.ps1')
Push-Location $root
try {
    dotnet build Arcanum.slnx --configuration $Configuration --verbosity minimal -m:1
    if ($LASTEXITCODE -ne 0) { throw 'Arcanum did not build.' }
    dotnet run --project tests/Arcanum.Checks --configuration $Configuration --no-build
    if ($LASTEXITCODE -ne 0) { throw 'Arcanum conversation verification failed.' }
}
finally {
    Pop-Location
}
