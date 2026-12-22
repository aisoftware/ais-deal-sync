# ais-deal-sync

On-prem publisher that moves the weekly Florida deal shortlist into the DealDesk deal mart (Neon).
Spec: [`SPEC.md`](SPEC.md) (AIS-SPEC-SYNC-001). Contract: [`contracts/shortlist.v1.schema.json`](contracts/shortlist.v1.schema.json).

```
deal-finder (Jetson) ─► shortlist.v1 JSON ─► AisDealSync publish (ais) ─► Neon ─► dealdesk.thinkai.com
```

## Commands

```
AisDealSync validate --input shortlist.json             # checks the file, writes nothing
AisDealSync publish  --input shortlist.json [--dry-run] [--force]
AisDealSync status   [--limit 10]
```

Exit codes: 0 ok · 1 refused · 2 publish failed · 3 configuration error.

What a publish does:

- Validates every deal; rejects bad rows one by one and refuses the run if more than 10% are bad.
- Applies the compliance guardrails (SDF confidence cap, `hold` on thin evidence, s. 501.1377 and mail-first flags).
- Adds new deals; refreshes scores, offer math and evidence on existing ones. **Never** changes a deal's stage,
  assignee or the team's notes.
- On a complete run, flags deals that dropped out of the shortlist instead of deleting them; the flag clears if they
  come back. Applies `resolved` entries as flags.
- Leaves `MOCK-` demo rows alone.
- Records every run in `sync_runs`; DealDesk's header shows "Synced n days ago" and turns amber after 8 days.

## Install on `ais`

Requires the .NET 10 runtime.

```powershell
# 1. Build (from a clone on aisdev or ais)
dotnet publish src/AisDealSync -c Release -r win-x64 --self-contained false -o C:\ais\deal-sync\bin

# 2. Secret: as the service account that will run the task, set the Neon UNPOOLED connection string
#    (Vercel > dealdesk > Storage > Neon > DATABASE_URL_UNPOOLED). Keep it out of the repo and out of logs.
[Environment]::SetEnvironmentVariable("DEALDESK_DATABASE_URL", "<paste here>", "User")

# 3. Check the connection without writing anything
C:\ais\deal-sync\bin\AisDealSync.exe status

# 4. Register the weekly task (elevated PowerShell; prompts for the service account password)
.\scripts\install-task.ps1 -RunAs "AIS\svc-dealsync" -Day Monday -At "06:15"
```

Each week the scoring run drops its file in `C:\ais\deal-sync\inbox\`. `run-sync.ps1` validates and publishes the
newest file, moves it to `processed\` (or `failed\` when refused), and writes a log to `logs\`. A failed publish
leaves the file in `inbox\` so the task's retries pick it up. Logs are never deleted automatically.

## Deal-finder v0 (`AisDealFinder`)

Builds the weekly Escambia and Santa Rosa shortlist so there is something real to publish. Bridge (dataset `pensacola`) only carries
active listings, so v0 looks for **stale active listings**: long days on market against the ZIP norm, price cuts, or
as-is / investor wording in the remarks. Each listing is joined to the DOR roll (`FloridaPropertyUpdate`, CO_NO 27 for Escambia, 67 for Santa Rosa) by
parcel number (address + ZIP as a fallback) to add owner signals (absentee, no homestead), and valued from at least
three qualified DOR sales of similar homes in the last 24 months (same subdivision or condo building first, then the ZIP and the
county, limited to homes assessed at a similar value per square foot). Every deal carries two
flags: it is listed with another brokerage, so offers go agent-to-agent, and liens and taxes are not loaded yet, so a
title search comes before any offer. All weights and offer constants are placeholders until the Phase 3 backtest.

```powershell
dotnet publish src/AisDealFinder -c Release -r win-x64 --self-contained false -o C:\ais\deal-sync\bin

# Secrets for the service account (never in the repo or in chat)
[Environment]::SetEnvironmentVariable("AIS_SQL_CONNECTION", "Server=...;Database=...;Integrated Security=true;TrustServerCertificate=true", "User")
[Environment]::SetEnvironmentVariable("BRIDGE_ACCESS_TOKEN", "<server token>", "User")
# Optional: AIS_NAL_TABLE (default dbo.FloridaPropertyUpdate), BRIDGE_DATASET (default pensacola)

# One run by hand: writes inbox\escambia-santa-rosa-listings-<date>.json and snapshots\bridge-active-<date>.json
C:\ais\deal-sync\bin\AisDealFinder.exe run

# Weekly: finder then publisher in one task
.\scripts\install-task.ps1 -RunAs "AIS\svc-dealsync" -Day Monday -At "06:15" -RunFinder
```

`AisDealFinder.exe backtest` hides each recent sale, estimates it from the others and reports the error. Run it after any
change to the valuation.

`--counties "Escambia"` limits a run. A county with no parcels in the roll, or no matches, is skipped with a warning and
left out of the run's scope, so its deals in DealDesk aren't flagged as missing.

`--nal-csv` and `--bridge-json` run it from files instead of SQL Server and the API. The weekly Bridge snapshots are
kept so a later version can spot listings that disappear without selling (expired or withdrawn).

## Develop and test

```bash
dotnet build
dotnet test                       # unit tests

# integration tests need a migrated DealDesk database (never production):
#   cd ../dealdesk && DATABASE_URL=postgres://... npm run db:migrate
DEALDESK_TEST_DATABASE_URL=postgres://user:pass@localhost:5432/dd_test dotnet test
```

Integration tests work inside made-up counties with unique parcel IDs, so they never touch other rows.

## Not in v1

The county distress loaders (tax certificates, lis pendens, probate, code cases), off-market parcels (needs FDOR parcel geometry), outreach.
