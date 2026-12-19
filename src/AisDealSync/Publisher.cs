using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace AisDealSync;

public sealed record PublishOptions(bool DryRun = false, bool Force = false);

public sealed record PublishResult
{
    public string Status { get; init; } = "";
    public int? RunId { get; init; }
    public int Inserted { get; set; }
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    public int Dropped { get; set; }
    public int Resolved { get; set; }
    public int Rejected { get; init; }
    public List<DealIssue> RejectedDeals { get; init; } = [];
    public string? Message { get; init; }
}

/// <summary>
/// Publishes a validated shortlist into the DealDesk deal mart (AIS-SPEC-SYNC-001 §4–5).
/// Never writes a deal's status, assignee, or the team's own events.
/// </summary>
public sealed class Publisher(string connectionString)
{
    public const string DroppedFlagPrefix = "Not in latest deal-finder run";
    public const string ResolvedFlagPrefix = "Resolved:";
    public const decimal ScoreEventThreshold = 5m;

    public async Task<PublishResult> PublishAsync(Shortlist shortlist, PublishOptions options, CancellationToken ct = default)
    {
        var report = Validator.Validate(shortlist);
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        if (report.Refused)
        {
            var detail = report.EnvelopeOk ? report.RefusalReason : string.Join("; ", report.EnvelopeErrors);
            int? refusedRun = null;
            if (!options.DryRun && report.EnvelopeOk)
                refusedRun = await InsertRunAsync(conn, shortlist, "refused", report.Rejected.Count, detail, ct);
            return new PublishResult
            {
                Status = "refused", RunId = refusedRun, Rejected = report.Rejected.Count,
                RejectedDeals = report.Rejected, Message = detail,
            };
        }

        if (!options.Force && await RunKeySucceededAsync(conn, shortlist.RunKey, ct))
        {
            return new PublishResult
            {
                Status = "refused",
                Message = $"Run '{shortlist.RunKey}' was already published. Use --force to publish it again.",
            };
        }

        // The run record is committed on its own so a failed publish still leaves a trace.
        int? runId = options.DryRun ? null : await InsertRunAsync(conn, shortlist, "running", report.Rejected.Count, null, ct);
        var result = new PublishResult
        {
            Status = options.DryRun ? "dry_run" : "succeeded", RunId = runId,
            Rejected = report.Rejected.Count, RejectedDeals = report.Rejected,
        };

        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var runDate = shortlist.GeneratedAt.UtcDateTime.ToString("yyyy-MM-dd");
            var label = $"sync run {shortlist.RunKey}";
            var publishedIds = new List<string>();

            foreach (var raw in report.ValidDeals)
            {
                var d = Guardrails.Apply(raw);
                publishedIds.Add(d.DealId);
                await UpsertParcelAsync(conn, tx, d, ct);
                var outcome = await UpsertDealAsync(conn, tx, d, runId, label, ct);
                switch (outcome)
                {
                    case DealOutcome.Inserted: result.Inserted++; break;
                    case DealOutcome.Updated: result.Updated++; break;
                    default: result.Unchanged++; break;
                }
            }

            foreach (var r in shortlist.Resolved)
            {
                if (await ResolveAsync(conn, tx, Keys.Deal(r.CountyCode, r.ParcelId), r.Reason, runDate, label, ct))
                    result.Resolved++;
            }

            if (shortlist.Complete)
                result.Dropped = await MarkDroppedAsync(conn, tx, shortlist.Scope.Counties, publishedIds, runDate, label, ct);

            if (options.DryRun)
            {
                await tx.RollbackAsync(ct);
                return result with { Message = "Dry run: nothing was written." };
            }

            await FinishRunAsync(conn, tx, runId!.Value, result, ct);
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            if (runId is { } id) await FailRunAsync(conn, id, ex.Message, CancellationToken.None);
            throw;
        }
    }

    public async Task<List<RunSummary>> RecentRunsAsync(int limit, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, run_key, source, status, started_at, finished_at, inserted, updated, unchanged, dropped, resolved, rejected, notes
            FROM sync_runs ORDER BY started_at DESC LIMIT @limit
            """, conn);
        cmd.Parameters.AddWithValue("limit", limit);
        var list = new List<RunSummary>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new RunSummary(
                r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5),
                r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11),
                r.IsDBNull(12) ? null : r.GetString(12)));
        }
        return list;
    }

    // ---------------------------------------------------------------- run records

    private static async Task<bool> RunKeySucceededAsync(NpgsqlConnection conn, string runKey, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT 1 FROM sync_runs WHERE run_key = @k AND status = 'succeeded' LIMIT 1", conn);
        cmd.Parameters.AddWithValue("k", runKey);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<int> InsertRunAsync(NpgsqlConnection conn, Shortlist s, string status, int rejected, string? notes, CancellationToken ct)
    {
        // run_key is unique; a forced re-publish or a retry after failure reuses the key, so older rows keep a suffix.
        await using (var rename = new NpgsqlCommand(
            "UPDATE sync_runs SET run_key = run_key || '#' || id WHERE run_key = @k", conn))
        {
            rename.Parameters.AddWithValue("k", s.RunKey);
            await rename.ExecuteNonQueryAsync(ct);
        }
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO sync_runs (source, run_key, status, generated_at, scope, rejected, notes, finished_at)
            VALUES (@source, @key, @status, @generated, @scope, @rejected, @notes,
                    CASE WHEN @status = 'running' THEN NULL ELSE now() END)
            RETURNING id
            """, conn);
        cmd.Parameters.AddWithValue("source", s.Source);
        cmd.Parameters.AddWithValue("key", s.RunKey);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("generated", s.GeneratedAt);
        cmd.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Jsonb)
            { Value = JsonSerializer.Serialize(new { counties = s.Scope.Counties, complete = s.Complete }) });
        cmd.Parameters.AddWithValue("rejected", rejected);
        cmd.Parameters.Add(new NpgsqlParameter("notes", NpgsqlDbType.Text) { Value = (object?)notes ?? DBNull.Value });
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task FinishRunAsync(NpgsqlConnection conn, NpgsqlTransaction tx, int runId, PublishResult r, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE sync_runs SET status = 'succeeded', finished_at = now(), rows_loaded = @loaded,
              inserted = @ins, updated = @upd, unchanged = @unch, dropped = @drop, resolved = @res, rejected = @rej,
              notes = @notes
            WHERE id = @id
            """, conn, tx);
        cmd.Parameters.AddWithValue("id", runId);
        cmd.Parameters.AddWithValue("loaded", r.Inserted + r.Updated + r.Unchanged);
        cmd.Parameters.AddWithValue("ins", r.Inserted);
        cmd.Parameters.AddWithValue("upd", r.Updated);
        cmd.Parameters.AddWithValue("unch", r.Unchanged);
        cmd.Parameters.AddWithValue("drop", r.Dropped);
        cmd.Parameters.AddWithValue("res", r.Resolved);
        cmd.Parameters.AddWithValue("rej", r.Rejected);
        var notes = r.RejectedDeals.Count == 0
            ? null
            : "Rejected: " + string.Join("; ", r.RejectedDeals.Take(20).Select(x => $"{x.DealId}: {x.Reason}"));
        cmd.Parameters.Add(new NpgsqlParameter("notes", NpgsqlDbType.Text) { Value = (object?)notes ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task FailRunAsync(NpgsqlConnection conn, int runId, string error, CancellationToken ct)
    {
        try
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE sync_runs SET status = 'failed', finished_at = now(), notes = @n WHERE id = @id", conn);
            cmd.Parameters.AddWithValue("id", runId);
            cmd.Parameters.AddWithValue("n", error.Length > 2000 ? error[..2000] : error);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            // The original error is what matters; the run row stays 'running' if even this fails.
        }
    }

    // ---------------------------------------------------------------- parcels and deals

    private static async Task UpsertParcelAsync(NpgsqlConnection conn, NpgsqlTransaction tx, DealInput d, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO parcels (parcel_id, county, wave, address, city, zip, owner_name, mailing_state, homestead,
              year_built, living_sqft, just_value, flood_zone, geom, outline)
            VALUES (@id, @county, @wave, @address, @city, @zip, @owner, @mail, @homestead, @yb, @sqft, @jv, @flood,
              ST_SetSRID(ST_MakePoint(@lng, @lat), 4326),
              CASE WHEN @outline::text IS NULL THEN NULL ELSE ST_SetSRID(ST_GeomFromGeoJSON(@outline::text), 4326) END)
            ON CONFLICT (parcel_id) DO UPDATE SET
              county = EXCLUDED.county, wave = EXCLUDED.wave, address = EXCLUDED.address, city = EXCLUDED.city,
              zip = EXCLUDED.zip, owner_name = EXCLUDED.owner_name, mailing_state = EXCLUDED.mailing_state,
              homestead = EXCLUDED.homestead, year_built = EXCLUDED.year_built, living_sqft = EXCLUDED.living_sqft,
              just_value = EXCLUDED.just_value, flood_zone = EXCLUDED.flood_zone, geom = EXCLUDED.geom,
              outline = EXCLUDED.outline
            """, conn, tx);
        cmd.Parameters.AddWithValue("id", d.ParcelKey);
        cmd.Parameters.AddWithValue("county", d.County);
        cmd.Parameters.AddWithValue("wave", (short)d.Wave);
        cmd.Parameters.AddWithValue("address", d.Address);
        cmd.Parameters.AddWithValue("city", d.City);
        cmd.Parameters.AddWithValue("zip", d.Zip);
        cmd.Parameters.AddWithValue("owner", d.OwnerName);
        cmd.Parameters.Add(Nullable("mail", NpgsqlDbType.Text, d.MailingState));
        cmd.Parameters.AddWithValue("homestead", d.Homestead);
        cmd.Parameters.Add(Nullable("yb", NpgsqlDbType.Integer, d.YearBuilt));
        cmd.Parameters.Add(Nullable("sqft", NpgsqlDbType.Integer, d.LivingSqft));
        cmd.Parameters.Add(Nullable("jv", NpgsqlDbType.Numeric, d.JustValue));
        cmd.Parameters.Add(Nullable("flood", NpgsqlDbType.Text, d.FloodZone));
        cmd.Parameters.AddWithValue("lat", d.Lat);
        cmd.Parameters.AddWithValue("lng", d.Lng);
        var outline = d.Outline is { Count: >= 4 }
            ? JsonSerializer.Serialize(new { type = "Polygon", coordinates = new[] { d.Outline } })
            : null;
        cmd.Parameters.Add(Nullable("outline", NpgsqlDbType.Text, outline));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private enum DealOutcome { Inserted, Updated, Unchanged }

    private sealed record ExistingDeal(decimal StackScore, string[] Flags, string Fingerprint);

    private static async Task<DealOutcome> UpsertDealAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, DealInput d, int? runId, string label, CancellationToken ct)
    {
        var existing = await LoadExistingAsync(conn, tx, d.DealId, ct);

        // Keep flags the sync owns across runs (resolutions); a deal back in the shortlist loses its "dropped" flag.
        var flags = d.ComplianceFlags.ToList();
        if (existing is not null)
            flags.AddRange(existing.Flags.Where(f => f.StartsWith(ResolvedFlagPrefix, StringComparison.Ordinal) && !flags.Contains(f)));
        var fingerprint = Fingerprint(d, flags);

        if (existing is not null && existing.Fingerprint == fingerprint) return DealOutcome.Unchanged;

        await using (var cmd = new NpgsqlCommand(
            """
            INSERT INTO deals (id, parcel_id, stack_score, confidence, foreclosure_stage, delinquent_amount,
              certificate_age_years, probate, code_cases, arv, comp_count, comp_method, repair_tier, repairs, encumbrances,
              holding_costs, insurance_carry, mao, contract_price, wholesale_fee, exit, status, compliance_flags, sync_run_id)
            VALUES (@id, @parcel, @score, @conf, @fc, @delinq, @cert, @probate, @code, @arv, @comps, @method, @tier,
              @repairs, @enc, @hold, @ins, @mao, @contract, @fee, @exit, 'new', @flags, @run)
            ON CONFLICT (id) DO UPDATE SET
              stack_score = EXCLUDED.stack_score, confidence = EXCLUDED.confidence,
              foreclosure_stage = EXCLUDED.foreclosure_stage, delinquent_amount = EXCLUDED.delinquent_amount,
              certificate_age_years = EXCLUDED.certificate_age_years, probate = EXCLUDED.probate,
              code_cases = EXCLUDED.code_cases, arv = EXCLUDED.arv, comp_count = EXCLUDED.comp_count,
              comp_method = EXCLUDED.comp_method, repair_tier = EXCLUDED.repair_tier, repairs = EXCLUDED.repairs,
              encumbrances = EXCLUDED.encumbrances, holding_costs = EXCLUDED.holding_costs,
              insurance_carry = EXCLUDED.insurance_carry, mao = EXCLUDED.mao, contract_price = EXCLUDED.contract_price,
              wholesale_fee = EXCLUDED.wholesale_fee, exit = EXCLUDED.exit, compliance_flags = EXCLUDED.compliance_flags,
              sync_run_id = EXCLUDED.sync_run_id, updated_at = now()
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", d.DealId);
            cmd.Parameters.AddWithValue("parcel", d.ParcelKey);
            cmd.Parameters.AddWithValue("score", d.StackScore);
            cmd.Parameters.AddWithValue("conf", d.Confidence);
            cmd.Parameters.AddWithValue("fc", d.ForeclosureStage);
            cmd.Parameters.AddWithValue("delinq", d.DelinquentAmount);
            cmd.Parameters.AddWithValue("cert", d.CertificateAgeYears);
            cmd.Parameters.AddWithValue("probate", d.Probate);
            cmd.Parameters.AddWithValue("code", d.CodeCases);
            cmd.Parameters.AddWithValue("arv", d.Arv);
            cmd.Parameters.AddWithValue("comps", d.CompCount);
            cmd.Parameters.AddWithValue("method", d.CompMethod);
            cmd.Parameters.AddWithValue("tier", d.RepairTier);
            cmd.Parameters.AddWithValue("repairs", d.Repairs);
            cmd.Parameters.AddWithValue("enc", d.Encumbrances);
            cmd.Parameters.AddWithValue("hold", d.HoldingCosts);
            cmd.Parameters.AddWithValue("ins", d.InsuranceCarry);
            cmd.Parameters.AddWithValue("mao", d.Mao);
            cmd.Parameters.AddWithValue("contract", d.ContractPrice);
            cmd.Parameters.AddWithValue("fee", d.WholesaleFee);
            cmd.Parameters.AddWithValue("exit", d.Exit);
            cmd.Parameters.AddWithValue("flags", flags.ToArray());
            cmd.Parameters.Add(Nullable("run", NpgsqlDbType.Integer, runId));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Evidence always matches the latest run.
        await using (var del = new NpgsqlCommand("DELETE FROM deal_signals WHERE deal_id = @id", conn, tx))
        {
            del.Parameters.AddWithValue("id", d.DealId);
            await del.ExecuteNonQueryAsync(ct);
        }
        foreach (var s in d.Signals)
        {
            await using var ins = new NpgsqlCommand(
                "INSERT INTO deal_signals (deal_id, signal_type, source, source_date, detail, weight) VALUES (@id, @t, @s, @d, @detail, @w)",
                conn, tx);
            ins.Parameters.AddWithValue("id", d.DealId);
            ins.Parameters.AddWithValue("t", s.Type);
            ins.Parameters.AddWithValue("s", s.Source);
            ins.Parameters.AddWithValue("d", DateOnly.ParseExact(s.SourceDate, "yyyy-MM-dd"));
            ins.Parameters.AddWithValue("detail", s.Detail);
            ins.Parameters.AddWithValue("w", s.Weight);
            await ins.ExecuteNonQueryAsync(ct);
        }

        if (existing is null)
        {
            await LogEventAsync(conn, tx, d.DealId, $"Added by {label} (STACK {d.StackScore:0})", ct);
            return DealOutcome.Inserted;
        }
        var delta = d.StackScore - existing.StackScore;
        if (Math.Abs(delta) >= ScoreEventThreshold)
            await LogEventAsync(conn, tx, d.DealId, $"STACK {existing.StackScore:0} → {d.StackScore:0} ({label})", ct);
        if (existing.Flags.Any(f => f.StartsWith(DroppedFlagPrefix, StringComparison.Ordinal)))
            await LogEventAsync(conn, tx, d.DealId, $"Back in the shortlist ({label})", ct);
        return DealOutcome.Updated;
    }

    private static async Task<ExistingDeal?> LoadExistingAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT d.stack_score, d.compliance_flags,
              concat_ws('|', d.stack_score::numeric(10,4), d.confidence::numeric(10,4), d.foreclosure_stage,
                d.delinquent_amount::numeric(14,2), d.certificate_age_years, CASE WHEN d.probate THEN 'true' ELSE 'false' END, d.code_cases, d.arv::numeric(14,2),
                d.comp_count, d.comp_method, d.repair_tier, d.repairs::numeric(14,2), d.encumbrances::numeric(14,2),
                d.holding_costs::numeric(14,2), d.insurance_carry::numeric(14,2), d.mao::numeric(14,2),
                d.contract_price::numeric(14,2), d.wholesale_fee::numeric(14,2), d.exit,
                array_to_string(d.compliance_flags, '~'),
                (SELECT string_agg(concat_ws('^', s.signal_type, s.source, to_char(s.source_date, 'YYYY-MM-DD'), s.detail,
                   s.weight::numeric(10,4)), '~' ORDER BY s.signal_type COLLATE "C", s.source_date, s.detail COLLATE "C")
                 FROM deal_signals s WHERE s.deal_id = d.id))
            FROM deals d WHERE d.id = @id
            """, conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new ExistingDeal(r.GetDecimal(0), r.GetFieldValue<string[]>(1), r.GetString(2));
    }

    /// <summary>Same layout as the SQL fingerprint in <see cref="LoadExistingAsync"/>, so unchanged deals are skipped.</summary>
    internal static string Fingerprint(DealInput d, IReadOnlyList<string> flags)
    {
        static string N(decimal v, int places) => decimal.Round(v, places).ToString("F" + places, System.Globalization.CultureInfo.InvariantCulture);
        var signals = d.Signals
            .OrderBy(s => s.Type, StringComparer.Ordinal).ThenBy(s => s.SourceDate, StringComparer.Ordinal).ThenBy(s => s.Detail, StringComparer.Ordinal)
            .Select(s => string.Join('^', s.Type, s.Source, s.SourceDate, s.Detail, N(s.Weight, 4)));
        return string.Join('|',
            N(d.StackScore, 4), N(d.Confidence, 4), d.ForeclosureStage, N(d.DelinquentAmount, 2), d.CertificateAgeYears,
            d.Probate ? "true" : "false", d.CodeCases, N(d.Arv, 2), d.CompCount, d.CompMethod, d.RepairTier, N(d.Repairs, 2),
            N(d.Encumbrances, 2), N(d.HoldingCosts, 2), N(d.InsuranceCarry, 2), N(d.Mao, 2), N(d.ContractPrice, 2),
            N(d.WholesaleFee, 2), d.Exit, string.Join('~', flags), string.Join('~', signals));
    }

    // ---------------------------------------------------------------- resolutions and drops

    private static async Task<bool> ResolveAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string dealId, string reason, string runDate, string label, CancellationToken ct)
    {
        var flag = $"{ResolvedFlagPrefix} {reason.Trim()} ({runDate})";
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE deals SET compliance_flags = array_append(compliance_flags, @flag), updated_at = now()
            WHERE id = @id AND NOT (@flag = ANY(compliance_flags))
            """, conn, tx);
        cmd.Parameters.AddWithValue("id", dealId);
        cmd.Parameters.AddWithValue("flag", flag);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return false;
        await LogEventAsync(conn, tx, dealId, $"{flag} ({label})", ct);
        return true;
    }

    private static async Task<int> MarkDroppedAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, List<string> counties, List<string> publishedIds,
        string runDate, string label, CancellationToken ct)
    {
        var flag = $"{DroppedFlagPrefix} ({runDate})";
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE deals d SET compliance_flags = array_append(
                (SELECT coalesce(array_agg(f), '{}') FROM unnest(d.compliance_flags) f WHERE f NOT LIKE @prefix || '%'), @flag),
              updated_at = now()
            FROM parcels p
            WHERE p.parcel_id = d.parcel_id
              AND d.id LIKE 'fl-%'
              AND lower(p.county) = ANY(@counties)
              AND NOT (d.id = ANY(@published))
              AND NOT EXISTS (SELECT 1 FROM unnest(d.compliance_flags) f WHERE f LIKE @prefix || '%')
            RETURNING d.id
            """, conn, tx);
        cmd.Parameters.AddWithValue("flag", flag);
        cmd.Parameters.AddWithValue("prefix", DroppedFlagPrefix);
        cmd.Parameters.AddWithValue("counties", counties.Select(c => c.ToLowerInvariant()).ToArray());
        cmd.Parameters.AddWithValue("published", publishedIds.ToArray());
        var dropped = new List<string>();
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) dropped.Add(r.GetString(0));
        foreach (var id in dropped) await LogEventAsync(conn, tx, id, $"{flag}; left in place for the team ({label})", ct);
        return dropped.Count;
    }

    private static async Task LogEventAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string dealId, string detail, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO deal_events (deal_id, actor_email, kind, detail) VALUES (@id, 'sync@ais-deal-sync', 'sync', @detail)",
            conn, tx);
        cmd.Parameters.AddWithValue("id", dealId);
        cmd.Parameters.AddWithValue("detail", detail);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlParameter Nullable(string name, NpgsqlDbType type, object? value) =>
        new(name, type) { Value = value ?? DBNull.Value };
}

public sealed record RunSummary(
    int Id, string? RunKey, string Source, string Status, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    int Inserted, int Updated, int Unchanged, int Dropped, int Resolved, int Rejected, string? Notes);
