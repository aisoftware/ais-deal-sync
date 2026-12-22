# AIS-SPEC-SYNC-001 — ais-deal-sync

Control: AIS-SPEC-SYNC-001 · Status: v1 build spec · Date: 2026-12-19 · Owner: Larry Brooks · -LAB

## 1. Bottom line

`ais-deal-sync` is the on-prem process that moves the weekly Florida deal shortlist into the DealDesk deal mart
(Neon Postgres). v1 builds the **publisher**: a .NET 10 console app that reads a shortlist file produced by the
deal-finder (AIS-PRMPT-002), validates it, applies compliance guardrails, and upserts it into Neon without ever
overwriting the team's own work. DealDesk gets a **last-sync indicator** so a missed run is visible within a day.

Loaders (county sources into SQL Server) and the scoring run (Jetson) are separate components with their own
specs. This publisher defines the contract they must produce.

## 2. Where it sits

```
Loaders (C#, on ais) ─► SQL Server stg_* ─► Deal-finder scoring (Jetson, AIS-PRMPT-002)
                                                    │ writes shortlist.v1 JSON
                                                    ▼
                                AisDealSync publish (C#, on ais, Task Scheduler)
                                                    │ outbound TLS only
                                                    ▼
                                    Neon deal mart ─► DealDesk (Vercel)
```

- Outbound connections only. No inbound port, so the AT&T dynamic address is irrelevant.
- Raw county and MLS records never leave `ais`; only the scored shortlist and its evidence are published.

## 3. Contract: `shortlist.v1`

JSON file, UTF-8. Schema: `contracts/shortlist.v1.schema.json`. Sample: `contracts/sample-shortlist.json`.

Run envelope:

| Field | Type | Rule |
| --- | --- | --- |
| `schema` | string | Must equal `ais.dealdesk.shortlist/v1` |
| `runKey` | string | Unique per run, e.g. `2026-12-21-wave1`. Re-publishing a succeeded run key is refused unless `--force` |
| `generatedAt` | ISO 8601 | When scoring finished |
| `source` | string | e.g. `AIS-PRMPT-002 deal-finder` |
| `scope.counties` | string[] | Counties this run covered, e.g. `["Escambia"]` |
| `complete` | bool | True when the run covered its whole scope. Only complete runs can mark deals as dropped |
| `deals` | Deal[] | The ranked shortlist |
| `resolved` | Resolution[] | Optional. Parcels whose distress ended (taxes paid, case dismissed, sold) |

Deal (one per parcel):

| Field | Rule |
| --- | --- |
| `countyCode` | FL DOR county number, 1–67 (Escambia = 27) |
| `parcelId` | County parcel ID as issued. Stored key is `{countyCode}-{parcelId}`. `MOCK-` prefixes are refused |
| `county`, `wave` | County name; wave 1, 2 or 3 |
| `address`, `city`, `zip` | Situs address; ZIP is 5 digits |
| `ownerName`, `mailingState`, `homestead` | From DOR NAL. Owner name is display-only, never a scoring input |
| `yearBuilt`, `livingSqft`, `justValue`, `floodZone` | Property facts |
| `lat`, `lng` | County/FDOR parcel point. Must fall inside Florida (lat 24.3–31.1, lng −87.7 to −79.8). Never a Google geocode |
| `outline` | Optional closed ring of `[lng, lat]` pairs |
| `stackScore` | 0–100 |
| `confidence` | 0–1 |
| `foreclosureStage` | `none` · `lis_pendens` · `judgment` · `sale_scheduled` |
| `delinquentAmount`, `certificateAgeYears`, `probate`, `codeCases` | Distress facts |
| `arv`, `compCount`, `compMethod` | `compMethod` is `BRIDGE` · `SDF` · `BOTH` |
| `repairTier`, `repairs`, `encumbrances`, `holdingCosts`, `insuranceCarry` | Tier is `cosmetic` · `moderate` · `heavy`; amounts ≥ 0 |
| `mao`, `contractPrice`, `wholesaleFee` | Offer math, dollars |
| `exit` | `wholesale` · `flip` · `list` · `hold` · `pass` · `screen_only` |
| `complianceFlags` | string[] |
| `signals` | At least one: `{ type, source, sourceDate, detail, weight }`, type from the DealDesk signal list |

Resolution: `{ countyCode, parcelId, reason }`.

## 4. Publish rules

All writes for one run happen in a single transaction. If anything fails, nothing changes except the run record,
which is marked `failed` with the error.

1. **Validate.** Each deal is checked against §3. Invalid deals are rejected individually and listed in the report.
   If more than 10% of a run is invalid, the whole run is refused (protects the deal mart from a bad scoring run).
2. **Guardrails** (applied by the publisher regardless of what the input says):
   - `SDF` comps: confidence capped at 0.70.
   - `compCount < 3` or `confidence < 0.60`: exit forced to `hold`.
   - Homestead with any foreclosure stage: adds the s. 501.1377 counsel-review flag.
   - Probate: adds the mail-first, personal-representative flag. Foreclosure: adds the mail-first, no-affiliation flag.
3. **Parcels** are upserted (all fields refreshed).
4. **Deals** use the stable id `fl-{countyCode}-{parcelId}`.
   - New: inserted with status `new`, no assignee, and a "Added by sync run" event.
   - Existing: scores, offer math, exit and flags refresh. **Status, assignee, notes and events created by the team
     are never touched.** A "STACK a → b" event is written when the score moves by 5 or more.
   - Signals for the deal are replaced with the run's signals, so the evidence always matches the latest run.
5. **Dropped.** On a `complete` run, a published deal (`fl-` id) in a covered county that is missing from the run
   gets the flag "Not in latest deal-finder run (date)" and one event. It is not deleted. If it returns, the flag
   is removed.
6. **Resolved.** Each resolution adds "Resolved: reason (date)" and an event. Status is left for the team.
7. **Mock rows** (`MOCK-` parcels) are never modified or dropped by a real run.

## 5. Run record

Every run writes a `sync_runs` row (DealDesk migration 003): `run_key`, `source`, `status`
(`running` · `succeeded` · `failed` · `refused`), counts (`inserted`, `updated`, `unchanged`, `dropped`, `resolved`,
`rejected`), `scope`, `notes`, `started_at`, `finished_at`. DealDesk reads the latest succeeded non-mock run for its
"Last sync" indicator and turns it amber after 8 days.

## 6. Commands

```
AisDealSync validate --input <file>            # checks the file, writes nothing
AisDealSync publish  --input <file> [--dry-run] [--force]
AisDealSync status   [--limit 10]              # recent runs from sync_runs
```

Exit codes: 0 success · 1 validation refused · 2 publish failed · 3 configuration error.

## 7. Configuration and secrets

- `DEALDESK_DATABASE_URL`: Neon **unpooled** connection string (`DATABASE_URL_UNPOOLED` in Vercel), as a
  `postgres://` URL or Npgsql keyword string. Stored as a machine-level environment variable on `ais` that only the
  service account can read. Never committed, never logged.
- TLS required (`SSL Mode=Require` or stricter).

## 8. Scheduling

Windows Task Scheduler on `ais`, weekly (default Monday 06:15 Central), after the scoring run writes its file to
`C:\ais\deal-sync\inbox\`. `scripts/install-task.ps1` registers it; `scripts/run-sync.ps1` publishes the newest file,
archives it to `processed\`, and writes a log to `logs\`.

## 9. Out of scope for v1

- SQL Server as a direct source (v1.1, once it can be tested against `ais`).
- County loaders and the scoring run (own specs).
- Outreach, DNC scrubbing and Quo integration.

## 10. Acceptance

- Validation rejects each rule in §3 with a readable reason; the 10% refusal works.
- Guardrails in §4.2 hold even when the input says otherwise.
- Re-running the same file changes nothing (idempotent); re-using a succeeded run key is refused without `--force`.
- A team member's status, assignee and notes survive a publish that updates the deal.
- Dropped and resolved flags appear and clear as described; mock rows are untouched.
- DealDesk shows the last sync time and turns amber when stale.

## Addendum A: county records (2026-12-22)

**Goal.** Surface owners under tax or foreclosure pressure in Escambia and Santa Rosa, listed or not, from sources whose terms allow it.

**Checks written first** (`tests/AisDealSync.Tests/CountyRecordsTests.cs`):
1. A redeemed, sold or past tax sale never becomes a deal.
2. Taxes are subtracted once, even when two files list the same year; this year's bill isn't late until April 1.
3. A homestead opening bid is reduced by half the assessed value before it counts as debt.
4. A filing with an unknown payoff is held, never given an exit.
5. A shared name or a lender's name never picks a home.
6. A listed home never appears as off-market.
7. The tax flag names the lists that were checked, and nothing more.
8. A refused or changed web page is reported; it never reads as "no sales".

**Placeholders to calibrate:** the record weights, the two-year rule, the 18-month lis pendens window, moderate repairs for unseen homes.

**Proven live (2026-12-22):** the state parcel map, both counties. The clerk's site answered a program with a browser check, so saved pages are the fallback.

**Proven on real data (2026-12-22):** six saved clerk pages gave 466 files, 215 open; 164 matched a home, every one was placed on the map, 126 became deals.

**Still to prove on real data:** each county's certificate, lis pendens and foreclosure file layout.
