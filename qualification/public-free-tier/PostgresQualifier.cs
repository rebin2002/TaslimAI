using System.Globalization;
using System.Text.Json;
using Npgsql;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class OfflinePostgresQualification
{
    private static readonly DateTimeOffset Clock = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly int Port = int.Parse(Environment.GetEnvironmentVariable("TASLIM_QUALIFIER_PORT") ?? throw new InvalidOperationException("Run via qualification/public-free-tier/run.sh."), CultureInfo.InvariantCulture);
    private static readonly Guid Cluster = Guid.Parse(Environment.GetEnvironmentVariable("TASLIM_QUALIFIER_CLUSTER") ?? throw new InvalidOperationException("Missing temporary cluster identifier."));
    private static string Connection => new NpgsqlConnectionStringBuilder { Host = "127.0.0.1", Port = Port, Database = "postgres", Username = "qualifier699", Pooling = false, Timeout = 5 }.ToString();
    private static PublicFreeTierAdmissionRequest Request(Guid user, Guid workspace, string key, decimal quote) =>
        new(true, user, workspace, true, true, true, true, PublicFreeTierPlan.Free, PublicFreeTierCapability.TextChat, 20, 40, quote, "USD", "synthetic-fixture", key);
    private static async Task<NpgsqlConnection> Open()
    {
        var db = new NpgsqlConnection(Connection);
        await db.OpenAsync();
        try
        {
            await using var marker = new NpgsqlCommand("select current_setting('cluster_name')", db);
            if (!string.Equals(await marker.ExecuteScalarAsync() as string, Cluster.ToString("N"), StringComparison.Ordinal))
                throw new InvalidOperationException("Target is not the isolated qualification cluster.");
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private sealed class PgFixture : IPublicFreeTierSpendLedger
    {
        private static async Task LockBudget(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
        {
            await using var fence = new NpgsqlCommand("select pg_advisory_xact_lock(699)", db, tx);
            await fence.ExecuteScalarAsync(token);
        }

        public static async Task Initialize()
        {
            await using var db = await Open();
            await using var cmd = new NpgsqlCommand("""
                CREATE TABLE IF NOT EXISTS fixture_exposures (
                  id uuid primary key, user_id uuid not null, workspace_id uuid not null, operation text not null,
                  payload text not null, bucket_day date not null, held numeric not null check (held >= 0),
                  status text not null, dispatch_key text, completion_key text, outcome integer,
                  unique(user_id,workspace_id,operation));
                TRUNCATE TABLE fixture_exposures;
                """, db);
            await cmd.ExecuteNonQueryAsync();
        }
        public async Task<PublicFreeTierReservationResult> TryReserveBeforeProviderCallAsync(PublicFreeTierAdmissionRequest request, CancellationToken token = default)
        {
            await using var db = await Open();
            await using var tx = await db.BeginTransactionAsync(token);
            await LockBudget(db, tx, token);
            var payload = JsonSerializer.Serialize(request);
            await using (var existing = new NpgsqlCommand("select id,payload,status from fixture_exposures where user_id=$1 and workspace_id=$2 and operation=$3", db, tx))
            {
                existing.Parameters.Add(new() { Value = request.UserId });
                existing.Parameters.Add(new() { Value = request.WorkspaceId });
                existing.Parameters.Add(new() { Value = request.IdempotencyKey });
                await using var result = await existing.ExecuteReaderAsync(token);
                if (await result.ReadAsync(token))
                    return new(false, result.GetGuid(0), result.GetString(1) == payload, PublicFreeTierAdmissionDecision.Deny(409, "DUPLICATE", "Previously reserved"), Enum.Parse<PublicFreeTierReservationState>(result.GetString(2)));
            }
            var day = DateOnly.FromDateTime(Clock.UtcDateTime);
            var week = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
            var month = new DateOnly(day.Year, day.Month, 1);
            await using var aggregate = new NpgsqlCommand("""
                select
                  count(*) filter(where user_id=$1 and bucket_day=$3)::integer, count(*) filter(where user_id=$1 and bucket_day between $4 and $3)::integer,
                  coalesce(sum(held) filter(where user_id=$1 and bucket_day=$3),0),coalesce(sum(held) filter(where user_id=$1 and bucket_day between $5 and $3),0),
                  coalesce(sum(held) filter(where workspace_id=$2 and bucket_day=$3),0),coalesce(sum(held) filter(where workspace_id=$2 and bucket_day between $5 and $3),0),
                  coalesce(sum(held) filter(where bucket_day=$3),0),coalesce(sum(held) filter(where bucket_day between $5 and $3),0),
                  count(*) filter(where status='ReconciliationRequired')::integer
                from fixture_exposures
                """, db, tx);
            foreach (var v in new object[] { request.UserId, request.WorkspaceId, day, week, month }) aggregate.Parameters.Add(new() { Value = v });
            PublicFreeTierExposureSnapshot snapshot;
            await using (var reader = await aggregate.ExecuteReaderAsync(token))
            {
                await reader.ReadAsync(token);
                snapshot = new(request.UserId, request.WorkspaceId, Clock, day, week, month, reader.GetInt32(0), reader.GetInt32(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetDecimal(6), reader.GetDecimal(7), reader.GetInt32(8));
            }
            var decision = PublicFreeTierPolicy.Evaluate(request, snapshot, new PublicFreeTierPolicyOptions { Enabled = true }, Clock);
            if (!decision.Allowed) return new(false, null, false, decision);
            var id = Guid.NewGuid();
            await using var add = new NpgsqlCommand("insert into fixture_exposures(id,user_id,workspace_id,operation,payload,bucket_day,held,status) values($1,$2,$3,$4,$5,$6,$7,'Reserved')", db, tx);
            foreach (var v in new object[] { id, request.UserId, request.WorkspaceId, request.IdempotencyKey, payload, day, request.EstimatedProviderCostUsd!.Value }) add.Parameters.Add(new() { Value = v });
            await add.ExecuteNonQueryAsync(token);
            await tx.CommitAsync(token);
            return new(true, id, false, decision, PublicFreeTierReservationState.Reserved);
        }
        public async Task<PublicFreeTierDispatchAuthorizationResult> TryAuthorizeProviderDispatchAsync(Guid id, string key, CancellationToken ct = default)
        {
            await using var db = await Open();
            await using var cmd = new NpgsqlCommand("update fixture_exposures set status='Dispatched',dispatch_key=$2 where id=$1 and status='Reserved'", db);
            cmd.Parameters.Add(new() { Value = id });
            cmd.Parameters.Add(new() { Value = key });
            var granted = await cmd.ExecuteNonQueryAsync(ct) == 1;
            return new(granted, false, granted ? PublicFreeTierReservationState.Dispatched : PublicFreeTierReservationState.None, granted ? "DISPATCHED" : "NO_PERMIT");
        }
        public async Task<PublicFreeTierSettlementResult> RecordProviderOutcomeAsync(Guid id, string key, PublicFreeTierProviderOutcome outcome, bool known, decimal? actual, CancellationToken ct = default)
        {
            if (known && (!actual.HasValue || actual < 0m) || !known && actual.HasValue) return new(false, false, true, "INVALID");
            var sql = known
                ? "update fixture_exposures set status='Settled',completion_key=$2,outcome=$3,held=$4 where id=$1 and status in ('Dispatched','ReconciliationRequired')"
                : "update fixture_exposures set status='ReconciliationRequired',completion_key=$2,outcome=$3 where id=$1 and status='Dispatched'";
            await using var db = await Open();
            await using var transaction = await db.BeginTransactionAsync(ct);
            await LockBudget(db, transaction, ct);
            await using var cmd = new NpgsqlCommand(sql, db, transaction);
            cmd.Parameters.Add(new() { Value = id });
            cmd.Parameters.Add(new() { Value = key });
            cmd.Parameters.Add(new() { Value = (int)outcome });
            if (known) cmd.Parameters.Add(new() { Value = actual!.Value });
            var applied = await cmd.ExecuteNonQueryAsync(ct) == 1;
            await transaction.CommitAsync(ct);
            return new(applied, false, !known, known ? "SETTLED" : "UNKNOWN");
        }
        public async Task<PublicFreeTierSettlementResult> ReleaseUndispatchedAsync(Guid id, string key, CancellationToken ct = default)
        {
            await using var db = await Open();
            await using var transaction = await db.BeginTransactionAsync(ct);
            await LockBudget(db, transaction, ct);
            await using var cmd = new NpgsqlCommand("update fixture_exposures set held=0,status='Released',completion_key=$2 where id=$1 and status='Reserved'", db, transaction);
            cmd.Parameters.Add(new() { Value = id });
            cmd.Parameters.Add(new() { Value = key });
            var applied = await cmd.ExecuteNonQueryAsync(ct) == 1;
            await transaction.CommitAsync(ct);
            return new(applied, false, false, "RELEASE");
        }
    }

    [Fact]
    public async Task Concurrent_user_workspace_and_global_limits_hold_across_independent_connections()
    {
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        foreach (var (scope, expected) in new[] { ("user", 1), ("workspace", 4), ("global", 16) })
        {
            await PgFixture.Initialize();
            var reservations = Enumerable.Range(0, 24).Select(i => new PgFixture().TryReserveBeforeProviderCallAsync(
                Request(scope == "user" ? user : Guid.NewGuid(), scope == "workspace" ? workspace : Guid.NewGuid(), i.ToString(), 0.06m))).ToArray();
            var decisions = await Task.WhenAll(reservations);
            Assert.Equal(expected, decisions.Count(a => a.Reserved));
            Assert.All(decisions.Where(a => !a.Reserved), a => Assert.Equal(429, a.Decision.StatusCode));
        }
    }

    [Theory]
    [InlineData("USER", "0.45")]
    [InlineData("WORKSPACE", "0.95")]
    [InlineData("GLOBAL", "4.95")]
    public async Task Prior_day_exposure_counts_in_each_monthly_limit(string scope, string previousExposure)
    {
        await PgFixture.Initialize();
        var user = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        await using var db = await Open();
        await using var seed = new NpgsqlCommand("""
            insert into fixture_exposures(id,user_id,workspace_id,operation,payload,bucket_day,held,status)
            values($1,$2,$3,'previous-day','synthetic',$4,$5,'Settled')
            """, db);
        seed.Parameters.Add(new() { Value = Guid.NewGuid() });
        seed.Parameters.Add(new() { Value = scope == "USER" ? user : Guid.NewGuid() });
        seed.Parameters.Add(new() { Value = scope == "WORKSPACE" ? workspace : Guid.NewGuid() });
        seed.Parameters.Add(new() { Value = DateOnly.FromDateTime(Clock.UtcDateTime).AddDays(-1) });
        seed.Parameters.Add(new() { Value = decimal.Parse(previousExposure, CultureInfo.InvariantCulture) });
        await seed.ExecuteNonQueryAsync();
        var result = await new PgFixture().TryReserveBeforeProviderCallAsync(Request(user, workspace, "today", 0.06m));
        Assert.False(result.Reserved);
        Assert.Equal($"PUBLIC_FREE_TIER_{scope}_MONTHLY_SPEND_LIMIT", result.Decision.Code);
    }

    [Fact]
    public async Task Reopened_client_sees_one_hold_one_permit_and_an_unknown_outcome_remains_held()
    {
        await PgFixture.Initialize();
        var request = Request(Guid.NewGuid(), Guid.NewGuid(), "same", 0.06m);
        var rows = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => new PgFixture().TryReserveBeforeProviderCallAsync(request)));
        var held = Assert.Single(rows, x => x.Reserved);
        Assert.Equal(15, rows.Count(x => x.IsIdempotentReplay));
        var id = held.ReservationId!.Value;
        var permits = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => new PgFixture().TryAuthorizeProviderDispatchAsync(id, "physical-1")));
        Assert.Single(permits, p => p.DispatchAuthorized);
        var reopen = new PgFixture();
        Assert.False((await reopen.ReleaseUndispatchedAsync(id, "late-release")).Applied);
        Assert.True((await reopen.RecordProviderOutcomeAsync(id, "ambiguous", PublicFreeTierProviderOutcome.Failed, false, null)).ReconciliationRequired);
        Assert.False((await new PgFixture().TryReserveBeforeProviderCallAsync(Request(Guid.NewGuid(), Guid.NewGuid(), "next", 0.01m))).Reserved);
        Assert.True((await new PgFixture().RecordProviderOutcomeAsync(id, "verified", PublicFreeTierProviderOutcome.Succeeded, true, 0.03m)).Applied);
        Assert.True((await new PgFixture().TryReserveBeforeProviderCallAsync(Request(Guid.NewGuid(), Guid.NewGuid(), "next", 0.01m))).Reserved);
    }

    [Fact]
    public async Task Existing_gate_invokes_one_fake_for_duplicate_inputs_and_zero_for_unpriced_or_disallowed_work()
    {
        await PgFixture.Initialize();
        var req = Request(Guid.NewGuid(), Guid.NewGuid(), "one", 0.03m);
        int calls = 0;
        Task<PublicFreeTierProviderCallResult<string>> Fake(CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new PublicFreeTierProviderCallResult<string>("fixture", PublicFreeTierProviderOutcome.Succeeded, true, 0.02m));
        }
        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => new PublicFreeTierProviderDispatchGate(new PgFixture()).ExecuteAsync(req, "dispatch", "done", Fake)));
        Assert.Single(attempts, x => x.ProviderInvoked && x.OutcomeRecorded);
        Assert.Equal(1, calls);
        foreach (var c in new[] { PublicFreeTierCapability.ImageGeneration, PublicFreeTierCapability.VideoGeneration, PublicFreeTierCapability.BackgroundProviderJob, PublicFreeTierCapability.OtherProviderRoute })
            Assert.False((await new PublicFreeTierProviderDispatchGate(new PgFixture()).ExecuteAsync(req with { Capability = c, IdempotencyKey = c.ToString() }, "d", "s", Fake)).ProviderInvoked);
        Assert.False((await new PublicFreeTierProviderDispatchGate(new PgFixture()).ExecuteAsync(req with { EstimatedProviderCostUsd = null, IdempotencyKey = "unpriced" }, "d", "s", Fake)).ProviderInvoked);
        Assert.Equal(1, calls);
    }
}
