<#
.SYNOPSIS
    Publishes a framework-dependent Release build of Personal Server Manager.
.DESCRIPTION
    Runs tests, publishes to a staging folder, replaces the deployed files, and
    restarts the application. Persistent data is outside the deployment folder.
#>
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$destination = 'M:\Tools\PersonalServerManager'

if (-not $SkipTests) {
    Write-Host 'Running tests...' -ForegroundColor Cyan
    & dotnet test (Join-Path $root 'tests\PersonalServerManager.Tests\PersonalServerManager.Tests.csproj') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; aborting publish.' }
}

$staging = Join-Path ([IO.Path]::GetTempPath()) ('PSM-publish-' + [guid]::NewGuid().ToString('N'))
try {
    Write-Host 'Publishing Release (framework-dependent)...' -ForegroundColor Cyan
    & dotnet publish (Join-Path $root 'src\PersonalServerManager') -c Release -o $staging
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

    # The complete published wwwroot must be deployed: without it MapStaticAssets
    # serves empty files and the UI loses its styling.
    foreach ($relativePath in @('wwwroot\theme.css', 'wwwroot\icons\cws.ico', 'PersonalServerManager.staticwebassets.endpoints.json', 'PersonalServerManager.exe')) {
        $file = Get-Item -LiteralPath (Join-Path $staging $relativePath)
        if ($file.PSIsContainer -or $file.Length -eq 0) {
            throw "Publish output is missing or empty: $relativePath"
        }
    }

    if (-not (Test-Path -LiteralPath $destination)) {
        New-Item -ItemType Directory -Path $destination | Out-Null
    }
    $destination = (Resolve-Path -LiteralPath $destination).Path
    $exe = Join-Path $destination 'PersonalServerManager.exe'
    $running = Get-Process -Name 'PersonalServerManager' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and ($_.Path -ieq $exe) }
    foreach ($process in $running) {
        Stop-Process -Id $process.Id
        if (-not $process.WaitForExit(30000)) {
            throw "Process $($process.Id) did not stop; aborting publish."
        }
    }

    Get-ChildItem -LiteralPath $destination -Force | Remove-Item -Recurse -Force
    Get-ChildItem -LiteralPath $staging -Force | Copy-Item -Destination $destination -Recurse -Force

    foreach ($file in Get-ChildItem -LiteralPath $staging -Recurse -File -Force) {
        $relativePath = $file.FullName.Substring($staging.Length).TrimStart('\')
        $copied = Get-Item -LiteralPath (Join-Path $destination $relativePath)
        if ($copied.PSIsContainer -or $copied.Length -ne $file.Length) {
            throw "Deployed file does not match publish output: $relativePath"
        }
    }

    Start-Process -FilePath 'M:\Tools\Start_PSM.bat' -WorkingDirectory 'M:\Tools' -WindowStyle Hidden
    Write-Host "Published Personal Server Manager to $destination" -ForegroundColor Green
}
finally {
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}
