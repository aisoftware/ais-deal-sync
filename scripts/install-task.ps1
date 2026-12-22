<#
.SYNOPSIS
  Registers the weekly "AIS Deal Sync" scheduled task on the ais server (AIS-SPEC-SYNC-001 §8).
.EXAMPLE
  .\install-task.ps1 -RunAs "AIS\svc-dealsync" -At "06:15"
.NOTES
  Run from an elevated PowerShell. With -NoPassword the task runs as that account without a stored password (it can use
  this computer and the internet, but not Windows sign-in to other servers). Otherwise you are prompted for the service account password; it is passed to
  Task Scheduler and never written to disk. Set DEALDESK_DATABASE_URL as a user environment variable of that
  account before the first run (see README).
#>
param(
    [Parameter(Mandatory)] [string]$RunAs,
    [string]$Root = "C:\ais\deal-sync",
    [switch]$RunFinder,
    [switch]$NoPassword,
    [string]$At = "06:15",
    [ValidateSet("Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday")] [string]$Day = "Monday",
    [string]$TaskName = "AIS Deal Sync"
)
$ErrorActionPreference = "Stop"

New-Item -ItemType Directory -Force -Path (Join-Path $Root "scripts") | Out-Null
$source = Join-Path $PSScriptRoot "run-sync.ps1"
$target = Join-Path (Join-Path $Root "scripts") "run-sync.ps1"
# Copying a file onto itself is an error, so skip it when this already runs from the installed folder.
if ([IO.Path]::GetFullPath($source) -ne [IO.Path]::GetFullPath($target)) { Copy-Item $source $target -Force }

$action  = New-ScheduledTaskAction -Execute "powershell.exe" `
           -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$Root\scripts\run-sync.ps1`" -Root `"$Root`"$(if ($RunFinder) { ' -RunFinder' })"
$trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek $Day -At $At
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 30) `
            -ExecutionTimeLimit (New-TimeSpan -Hours 1)
$task = @{ TaskName = $TaskName; Action = $action; Trigger = $trigger; Settings = $settings; Force = $true; ErrorAction = "Stop" }
if ($NoPassword) {
    $task.Principal = New-ScheduledTaskPrincipal -UserId $RunAs -LogonType S4U -RunLevel Limited
} else {
    $cred = Get-Credential -UserName $RunAs -Message "Password for the account that runs the weekly deal sync"
    $task.User = $cred.UserName
    $task.Password = $cred.GetNetworkCredential().Password
    $task.RunLevel = "Limited"
}

try { Register-ScheduledTask @task | Out-Null }
catch { Write-Host "NOT registered: $($_.Exception.Message)" -ForegroundColor Red; exit 1 }
Write-Host "Registered '$TaskName': every $Day at $At as $RunAs. Test it with: Start-ScheduledTask -TaskName '$TaskName'"
