<#
.SYNOPSIS
    Stops the deployed Personal Server Manager and the servers it manages.
#>
param(
    [string]$Destination = 'M:\Tools\PersonalServerManager',
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $Destination 'PersonalServerManager.exe'
$running = @(Get-Process -Name 'PersonalServerManager' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and ($_.Path -ieq $exe) })
if ($running.Count -eq 0) {
    Write-Host 'Personal Server Manager is not running.'
    return
}

foreach ($process in $running) {
    $parentId = (Get-CimInstance Win32_Process -Filter "ProcessId = $($process.Id)").ParentProcessId
    $launcher = Get-CimInstance Win32_Process -Filter "ProcessId = $parentId" |
        Where-Object { $_.Name -eq 'cmd.exe' -and $_.CommandLine -match '\.bat' }

    Write-Host "Stopping Personal Server Manager (process $($process.Id)) and its managed servers..." -ForegroundColor Cyan
    # Ctrl+C lets PSM stop its managed servers; a helper sends it because it must leave its own console.
    $sendCtrlC = @"
Add-Type -Namespace Psm -Name Console -MemberDefinition '
[DllImport("kernel32.dll")] public static extern bool FreeConsole();
[DllImport("kernel32.dll")] public static extern bool AttachConsole(uint processId);
[DllImport("kernel32.dll")] public static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
[DllImport("kernel32.dll")] public static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);'
[void][Psm.Console]::FreeConsole()
if (-not [Psm.Console]::AttachConsole($($process.Id))) { exit 1 }
[void][Psm.Console]::SetConsoleCtrlHandler([IntPtr]::Zero, `$true)
if (-not [Psm.Console]::GenerateConsoleCtrlEvent(0, 0)) { exit 1 }
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($sendCtrlC))
    $helper = Start-Process powershell.exe -ArgumentList '-NoProfile', '-EncodedCommand', $encoded -WindowStyle Hidden -Wait -PassThru

    if ($helper.ExitCode -ne 0 -or -not $process.WaitForExit($TimeoutSeconds * 1000)) {
        Write-Warning 'Personal Server Manager did not shut down cleanly; forcing it to stop. Managed servers may still be running.'
        if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
        if (-not $process.WaitForExit(10000)) { throw "Process $($process.Id) did not stop." }
    }

    # Ctrl+C leaves the batch file waiting at "Terminate batch job (Y/N)?" in its hidden window.
    if ($launcher) { Stop-Process -Id $launcher.ProcessId -Force -ErrorAction SilentlyContinue }
}
Write-Host 'Personal Server Manager stopped.' -ForegroundColor Green
