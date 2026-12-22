<#
.SYNOPSIS
  Weekly ais-deal-sync run (AIS-SPEC-SYNC-001 §8). With -RunFinder, first builds this week's shortlist with
  AisDealFinder (active listings, county records in records\, DOR roll); then publishes the newest shortlist in inbox\ to DealDesk.
.NOTES
  Reads DEALDESK_DATABASE_URL (and, with -RunFinder, AIS_SQL_CONNECTION and BRIDGE_ACCESS_TOKEN) from the
  environment of the account the scheduled task runs as.
  Exit codes: 0 published (or nothing to do with -AllowEmpty) · 1 refused · 2 publish failed · 3 config · 4 no shortlist file
  · 5 the finder failed (nothing published this week).
#>
param(
    [string]$Root = "C:\ais\deal-sync",
    [switch]$AllowEmpty,
    [switch]$RunFinder
)
$ErrorActionPreference = "Stop"

$inbox     = Join-Path $Root "inbox"
$processed = Join-Path $Root "processed"
$failed    = Join-Path $Root "failed"
$logs      = Join-Path $Root "logs"
$snapshots = Join-Path $Root "snapshots"
$records   = Join-Path $Root "records"
$exe       = Join-Path $Root "bin\AisDealSync.exe"
$finder    = Join-Path $Root "bin\AisDealFinder.exe"
foreach ($d in $inbox, $processed, $failed, $logs, $snapshots, $records) { New-Item -ItemType Directory -Force -Path $d | Out-Null }

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$log   = Join-Path $logs "sync-$stamp.log"
function Log([string]$m) { "$(Get-Date -Format s)  $m" | Tee-Object -FilePath $log -Append }

# Runs a program and logs everything it prints. Windows PowerShell treats a program's error output as a script error,
# so "Stop" is lifted here: the exit code decides what happens next, and the message still reaches the log.
function Run([string]$program, [string[]]$arguments) {
    $ErrorActionPreference = "Continue"
    & $program @arguments 2>&1 | ForEach-Object { Log "$_" } | Out-Host
}

if (-not $env:DEALDESK_DATABASE_URL) { Log "DEALDESK_DATABASE_URL is not set for this account."; exit 3 }
if (-not (Test-Path $exe)) { Log "Publisher not found at $exe. Run dotnet publish first (see README)."; exit 3 }

if ($RunFinder) {
    if (-not (Test-Path $finder)) { Log "Finder not found at $finder. Run dotnet publish first (see README)."; exit 3 }
    Log "Building this week's shortlist"
    Run $finder @("run", "--out", $inbox, "--snapshots", $snapshots, "--records", $records)
    if ($LASTEXITCODE -ne 0) { Log "Finder failed (exit $LASTEXITCODE); nothing published."; exit 5 }
}

$file = Get-ChildItem -Path $inbox -Filter *.json -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $file) {
    Log "No shortlist in $inbox. The scoring run may not have finished."
    if ($AllowEmpty) { exit 0 } else { exit 4 }
}

Log "Validating $($file.Name)"
Run $exe @("validate", "--input", $file.FullName)
if ($LASTEXITCODE -ne 0) {
    Move-Item $file.FullName (Join-Path $failed "$stamp-$($file.Name)")
    Log "Validation refused; moved to failed\."
    exit 1
}

Log "Publishing $($file.Name)"
Run $exe @("publish", "--input", $file.FullName)
$code = $LASTEXITCODE
switch ($code) {
    0 { Move-Item $file.FullName (Join-Path $processed "$stamp-$($file.Name)"); Log "Done; moved to processed\." }
    1 { Move-Item $file.FullName (Join-Path $failed "$stamp-$($file.Name)"); Log "Refused; moved to failed\." }
    default { Log "Publish failed (exit $code); file left in inbox\ for the next attempt." }
}

exit $code
