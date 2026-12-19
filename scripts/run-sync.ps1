<#
.SYNOPSIS
  Weekly ais-deal-sync run (AIS-SPEC-SYNC-001 §8). Publishes the newest shortlist in inbox\ to DealDesk.
.NOTES
  Reads DEALDESK_DATABASE_URL from the environment of the account the scheduled task runs as.
  Exit codes: 0 published (or nothing to do with -AllowEmpty) · 1 refused · 2 publish failed · 3 config · 4 no shortlist file.
#>
param(
    [string]$Root = "C:\ais\deal-sync",
    [switch]$AllowEmpty
)
$ErrorActionPreference = "Stop"

$inbox     = Join-Path $Root "inbox"
$processed = Join-Path $Root "processed"
$failed    = Join-Path $Root "failed"
$logs      = Join-Path $Root "logs"
$exe       = Join-Path $Root "bin\AisDealSync.exe"
foreach ($d in $inbox, $processed, $failed, $logs) { New-Item -ItemType Directory -Force -Path $d | Out-Null }

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$log   = Join-Path $logs "sync-$stamp.log"
function Log([string]$m) { "$(Get-Date -Format s)  $m" | Tee-Object -FilePath $log -Append }

if (-not $env:DEALDESK_DATABASE_URL) { Log "DEALDESK_DATABASE_URL is not set for this account."; exit 3 }
if (-not (Test-Path $exe)) { Log "Publisher not found at $exe. Run dotnet publish first (see README)."; exit 3 }

$file = Get-ChildItem -Path $inbox -Filter *.json -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $file) {
    Log "No shortlist in $inbox. The scoring run may not have finished."
    if ($AllowEmpty) { exit 0 } else { exit 4 }
}

Log "Validating $($file.Name)"
& $exe validate --input $file.FullName *>&1 | ForEach-Object { Log $_ }
if ($LASTEXITCODE -ne 0) {
    Move-Item $file.FullName (Join-Path $failed "$stamp-$($file.Name)")
    Log "Validation refused; moved to failed\."
    exit 1
}

Log "Publishing $($file.Name)"
& $exe publish --input $file.FullName *>&1 | ForEach-Object { Log $_ }
$code = $LASTEXITCODE
switch ($code) {
    0 { Move-Item $file.FullName (Join-Path $processed "$stamp-$($file.Name)"); Log "Done; moved to processed\." }
    1 { Move-Item $file.FullName (Join-Path $failed "$stamp-$($file.Name)"); Log "Refused; moved to failed\." }
    default { Log "Publish failed (exit $code); file left in inbox\ for the next attempt." }
}

exit $code
