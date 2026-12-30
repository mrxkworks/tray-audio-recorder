param([switch]$Tests)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'TrayAudioRecorder.csproj'
$dist = Join-Path $root 'dist'
$staging = Join-Path ([System.IO.Path]::GetTempPath()) ("TrayAudioRecorderPublish-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $staging, $dist | Out-Null

try {
    dotnet publish $project `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $staging `
        -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $built = Join-Path $staging 'TrayAudioRecorder.exe'
    $info = (Get-Item $built).VersionInfo
    $version = "{0}.{1}.{2}" -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart
    $versioned = Join-Path $dist "TrayAudioRecorder-$version.exe"
    $canonical = Join-Path $dist 'TrayAudioRecorder.exe'
    Copy-Item -LiteralPath $built -Destination $versioned -Force
    Write-Host "Published: $versioned ($([math]::Round((Get-Item $versioned).Length / 1MB, 1)) MB)"

    try {
        Copy-Item -LiteralPath $built -Destination $canonical -Force
        Write-Host "Also copied to: $canonical"
    }
    catch {
        Write-Warning "dist\TrayAudioRecorder.exe is in use (is the app running?). The new build is still available as $versioned. Exit the running app and run this script again to update the main exe."
    }
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
}

if ($Tests) {
    & (Join-Path $root 'test.ps1')
    exit $LASTEXITCODE
}
