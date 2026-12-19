using AisDealSync;
using Npgsql;
using Xunit;

namespace AisDealSync.Tests;

/// <summary>Runs only when DEALDESK_TEST_DATABASE_URL points at a migrated DealDesk database (never production).</summary>
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PublisherIntegrationTests.EnvVar)))
            Skip = $"Set {PublisherIntegrationTests.EnvVar} to a migrated test database to run integration tests.";
    }
}

public class PublisherIntegrationTests
{
    public const string EnvVar = "DEALDESK_TEST_DATABASE_URL";

    // Each test works in its own made-up county so tests never touch each other's deals or real data.
    private readonly string _county = $"Testcounty{Guid.NewGuid():N}"[..20];
    private readonly string _prefix = $"T{Guid.NewGuid():N}"[..9];

    private static string Cs => Config.ToNpgsql(Environment.GetEnvironmentVariable(EnvVar)!);
    private static Publisher NewPublisher() => new(Cs);
    private DealInput Deal(int n) => TestData.Deal($"{_prefix}-{n}", _county);
    private Shortlist Run(string key, IEnumerable<DealInput> deals, bool complete = true, IEnumerable<Resolution>? resolved = null) =>
        TestData.Run($"{_prefix}-{key}", deals, _county, complete, resolved);

    [IntegrationFact]
    public async Task Publishes_new_deals_with_guardrails_and_a_run_record()
    {
        var r = await NewPublisher().PublishAsync(Run("r1", [Deal(1), Deal(2) with { Homestead = true, ForeclosureStage = "judgment" }]), new());

        Assert.Equal("succeeded", r.Status);
        Assert.Equal(2, r.Inserted);
        var flags = await Scalar<string[]>("SELECT compliance_flags FROM deals WHERE id = @id", Deal(2).DealId);
        Assert.Contains(Guardrails.HomesteadForeclosureFlag, flags);
        Assert.Equal("succeeded", await Scalar<string>("SELECT status FROM sync_runs WHERE id = @id", r.RunId!.Value));
        Assert.Equal(2, await Scalar<int>("SELECT inserted FROM sync_runs WHERE id = @id", r.RunId!.Value));
        Assert.Equal(2L, await Scalar<long>("SELECT count(*) FROM deal_signals WHERE deal_id = @id", Deal(1).DealId));
        Assert.Equal("new", await Scalar<string>("SELECT status FROM deals WHERE id = @id", Deal(1).DealId));
    }

    [IntegrationFact]
    public async Task Republishing_is_idempotent_and_needs_force()
    {
        var p = NewPublisher();
        var run = Run("r1", [Deal(1)]);
        await p.PublishAsync(run, new());

        var again = await p.PublishAsync(run, new());
        Assert.Equal("refused", again.Status);

        var forced = await p.PublishAsync(run, new(Force: true));
        Assert.Equal("succeeded", forced.Status);
        Assert.Equal(1, forced.Unchanged);
        Assert.Equal(0, forced.Updated);
    }

    [IntegrationFact]
    public async Task Team_work_survives_an_update_and_score_moves_are_logged()
    {
        var p = NewPublisher();
        await p.PublishAsync(Run("r1", [Deal(1)]), new());
        var id = Deal(1).DealId;
        var member = $"{_prefix}@example.com".ToLowerInvariant();
        await Exec("INSERT INTO team_members (email, role) VALUES (@id, 'acquisitions')", member);
        await Exec($"UPDATE deals SET status = 'contacted', assignee_email = '{member}' WHERE id = @id", id);
        await Exec("INSERT INTO deal_events (deal_id, actor_email, kind, detail) VALUES (@id, 'agent@example.com', 'note', 'Left voicemail')", id);

        var r = await p.PublishAsync(Run("r2", [Deal(1) with { StackScore = 72, Mao = 131000 }]), new());

        Assert.Equal(1, r.Updated);
        Assert.Equal("contacted", await Scalar<string>("SELECT status FROM deals WHERE id = @id", id));
        Assert.Equal(member, await Scalar<string>("SELECT assignee_email FROM deals WHERE id = @id", id));
        Assert.Equal(72m, await Scalar<decimal>("SELECT stack_score FROM deals WHERE id = @id", id));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM deal_events WHERE deal_id = @id AND kind = 'note'", id));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM deal_events WHERE deal_id = @id AND detail LIKE 'STACK 60 → 72%'", id));
    }

    [IntegrationFact]
    public async Task Missing_deals_are_flagged_not_deleted_and_the_flag_clears_when_they_return()
    {
        var p = NewPublisher();
        await p.PublishAsync(Run("r1", [Deal(1), Deal(2)]), new());

        var r2 = await p.PublishAsync(Run("r2", [Deal(1)]), new());
        Assert.Equal(1, r2.Dropped);
        var flags = await Scalar<string[]>("SELECT compliance_flags FROM deals WHERE id = @id", Deal(2).DealId);
        Assert.Contains(flags, f => f.StartsWith(Publisher.DroppedFlagPrefix));

        var r3 = await p.PublishAsync(Run("r3", [Deal(1)]), new());
        Assert.Equal(0, r3.Dropped); // already flagged; no duplicate flag or event

        var partial = await p.PublishAsync(Run("r4", [Deal(1)], complete: false), new());
        Assert.Equal(0, partial.Dropped);

        var r5 = await p.PublishAsync(Run("r5", [Deal(1), Deal(2)]), new());
        Assert.Equal(1, r5.Updated);
        flags = await Scalar<string[]>("SELECT compliance_flags FROM deals WHERE id = @id", Deal(2).DealId);
        Assert.DoesNotContain(flags, f => f.StartsWith(Publisher.DroppedFlagPrefix));
    }

    [IntegrationFact]
    public async Task Resolutions_add_one_flag_and_persist_while_the_deal_stays_listed()
    {
        var p = NewPublisher();
        await p.PublishAsync(Run("r1", [Deal(1)]), new());
        var res = new Resolution { CountyCode = 27, ParcelId = $"{_prefix}-1", Reason = "Delinquent taxes paid" };

        var r2 = await p.PublishAsync(Run("r2", [Deal(1)], resolved: [res]), new());
        Assert.Equal(1, r2.Resolved);
        var r3 = await p.PublishAsync(Run("r3", [Deal(1)], resolved: [res]), new());
        Assert.Equal(0, r3.Resolved);

        var flags = await Scalar<string[]>("SELECT compliance_flags FROM deals WHERE id = @id", Deal(1).DealId);
        Assert.Single(flags, f => f.StartsWith(Publisher.ResolvedFlagPrefix));
    }

    [IntegrationFact]
    public async Task Mock_rows_are_never_touched_by_a_real_run()
    {
        var mockParcel = $"MOCK-{_prefix}";
        await Exec(
            $"""
            INSERT INTO parcels (parcel_id, county, wave, address, city, zip, owner_name, homestead, geom)
            VALUES (@id, '{_county}', 1, '1 Mock St', 'Pensacola', '32503', 'Mock Owner', false, ST_SetSRID(ST_MakePoint(-87.21, 30.45), 4326))
            """, mockParcel);
        await Exec(
            """
            INSERT INTO deals (id, parcel_id, stack_score, confidence, arv, comp_count, comp_method, repair_tier, repairs,
              encumbrances, holding_costs, insurance_carry, mao, contract_price, wholesale_fee, exit)
            VALUES ('mock-' || @id, @id, 50, 0.8, 1, 3, 'BRIDGE', 'cosmetic', 0, 0, 0, 0, 0, 0, 0, 'list')
            """, mockParcel);

        var r = await NewPublisher().PublishAsync(Run("r1", [Deal(1)]), new());

        Assert.Equal(0, r.Dropped);
        var flags = await Scalar<string[]>("SELECT compliance_flags FROM deals WHERE id = 'mock-' || @id", mockParcel);
        Assert.Empty(flags);
    }

    [IntegrationFact]
    public async Task Dry_run_writes_nothing()
    {
        var r = await NewPublisher().PublishAsync(Run("r1", [Deal(1)]), new(DryRun: true));
        Assert.Equal("dry_run", r.Status);
        Assert.Equal(1, r.Inserted);
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM deals WHERE id = @id", Deal(1).DealId));
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM sync_runs WHERE run_key LIKE @id || '%'", $"{_prefix}-r1"));
    }

    [IntegrationFact]
    public async Task Refused_runs_write_only_a_refused_run_record()
    {
        var deals = Enumerable.Range(1, 4).Select(Deal).Append(Deal(9) with { Zip = "bad" });
        var r = await NewPublisher().PublishAsync(Run("r1", deals), new());
        Assert.Equal("refused", r.Status);
        Assert.Equal("refused", await Scalar<string>("SELECT status FROM sync_runs WHERE id = @id", r.RunId!.Value));
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM deals WHERE id = @id", Deal(1).DealId));
    }

    [IntegrationFact]
    public async Task A_failure_rolls_back_every_deal_and_marks_the_run_failed()
    {
        // A test-only trigger makes the second deal's insert fail partway through the run.
        var fn = $"fail_{_prefix}".ToLowerInvariant();
        var badId = Deal(2).DealId;
        await Exec(
            $"""
            CREATE FUNCTION {fn}() RETURNS trigger LANGUAGE plpgsql AS $f$
            BEGIN IF NEW.id = '{badId}' THEN RAISE EXCEPTION 'simulated failure'; END IF; RETURN NEW; END $f$;
            CREATE TRIGGER {fn} BEFORE INSERT ON deals FOR EACH ROW EXECUTE FUNCTION {fn}();
            """, 0);
        try
        {
            var ex = await Record.ExceptionAsync(() => NewPublisher().PublishAsync(Run("r1", [Deal(1), Deal(2)]), new()));
            Assert.NotNull(ex);
            Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM deals WHERE id = @id", Deal(1).DealId));
            Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM parcels WHERE parcel_id = @id", Deal(1).ParcelKey));
            Assert.Equal("failed", await Scalar<string>("SELECT status FROM sync_runs WHERE run_key = @id", $"{_prefix}-r1"));
        }
        finally
        {
            await Exec($"DROP TRIGGER IF EXISTS {fn} ON deals; DROP FUNCTION IF EXISTS {fn}();", 0);
        }
    }

    private static async Task Exec(string sql, object id)
    {
        await using var conn = new NpgsqlConnection(Cs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> Scalar<T>(string sql, object id)
    {
        await using var conn = new NpgsqlConnection(Cs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
