$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'tests\RecorderSmoke\RecorderSmoke.csproj'
$shots = Join-Path $root 'docs\screenshots'

Write-Host '=== Core smoke tests ==='
dotnet run --project $project -c Debug
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ''
Write-Host '=== UI / tray integration tests ==='
dotnet run --project $project -c Debug --no-build -- --ui $shots
exit $LASTEXITCODE
