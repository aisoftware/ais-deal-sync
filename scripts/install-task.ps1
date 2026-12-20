<#
.SYNOPSIS
  Registers the weekly "AIS Deal Sync" scheduled task on the ais server (AIS-SPEC-SYNC-001 §8).
.EXAMPLE
  .\install-task.ps1 -RunAs "AIS\svc-dealsync" -At "06:15"
.NOTES
  Run from an elevated PowerShell. You are prompted for the service account password; it is passed to
  Task Scheduler and never written to disk. Set DEALDESK_DATABASE_URL as a user environment variable of that
  account before the first run (see README).
#>
param(
    [Parameter(Mandatory)] [string]$RunAs,
    [string]$Root = "C:\ais\deal-sync",
    [switch]$RunFinder,
    [string]$At = "06:15",
    [ValidateSet("Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday")] [string]$Day = "Monday",
    [string]$TaskName = "AIS Deal Sync"
)
$ErrorActionPreference = "Stop"

New-Item -ItemType Directory -Force -Path (Join-Path $Root "scripts") | Out-Null
Copy-Item (Join-Path $PSScriptRoot "run-sync.ps1") (Join-Path $Root "scripts\run-sync.ps1") -Force

$action  = New-ScheduledTaskAction -Execute "powershell.exe" `
           -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$Root\scripts\run-sync.ps1`" -Root `"$Root`"$(if ($RunFinder) { ' -RunFinder' })"
$trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek $Day -At $At
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 30) `
            -ExecutionTimeLimit (New-TimeSpan -Hours 1)
$cred = Get-Credential -UserName $RunAs -Message "Password for the account that runs the weekly deal sync"

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings `
    -User $cred.UserName -Password $cred.GetNetworkCredential().Password -RunLevel Limited -Force | Out-Null
Write-Host "Registered '$TaskName': every $Day at $At as $RunAs. Test it with: Start-ScheduledTask -TaskName '$TaskName'"
