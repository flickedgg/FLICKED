using Flicked.Api.Controllers;
using Flicked.Api.Data;
using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flicked.Api.Tests;

[Collection("pool")]
public class ServerPoolTests(PoolFixture fixture)
{
    /* CurrentMatchId is a foreign key, so a claim has to name a match that exists.
       These two come from the seed data every database gets on migration. */
    private const int Match1 = 48213;
    private const int Match2 = 48190;

    [Fact]
    public async Task Claims_a_free_server()
    {
        await fixture.ResetServersAsync();
        await fixture.AddServerAsync("one");

        await using var db = fixture.NewContext();
        var claimed = await fixture.NewPool(db).ClaimAsync(ServerType.Competitive, matchId: Match1);

        Assert.NotNull(claimed);
        Assert.Equal(ServerStatus.Reserved, claimed.Status);
        Assert.Equal(Match1, claimed.CurrentMatchId);
        Assert.NotNull(claimed.LeaseUntil);
    }

    /* The reason the pool exists in this shape.

       Two matches fill up at the same instant and both reach for a server. With a
       plain "find idle, then update" they can both read the same row and both
       believe they have it, and ten players end up on a server already running
       somebody else's match. FOR UPDATE SKIP LOCKED is what stops that, and this
       is the test that would fail if somebody removed it. */
    [Fact]
    public async Task Two_matches_claiming_at_once_get_different_servers()
    {
        await fixture.ResetServersAsync();
        await fixture.AddServerAsync("a");
        await fixture.AddServerAsync("b");

        // Separate contexts, so these are genuinely two connections racing.
        await using var db1 = fixture.NewContext();
        await using var db2 = fixture.NewContext();

        var both = await Task.WhenAll(
            fixture.NewPool(db1).ClaimAsync(ServerType.Competitive, matchId: Match1),
            fixture.NewPool(db2).ClaimAsync(ServerType.Competitive, matchId: Match2));

        Assert.All(both, Assert.NotNull);
        Assert.NotEqual(both[0]!.Id, both[1]!.Id);

        // and the database agrees: one server per match, no sharing
        await using var check = fixture.NewContext();
        var claimed = await check.Servers.Where(s => s.CurrentMatchId != null).ToListAsync();
        Assert.Equal(2, claimed.Count);
        Assert.Equal(2, claimed.Select(s => s.CurrentMatchId).Distinct().Count());
    }

    [Fact]
    public async Task Only_one_wins_when_there_is_a_single_server()
    {
        await fixture.ResetServersAsync();
        await fixture.AddServerAsync("only");

        await using var db1 = fixture.NewContext();
        await using var db2 = fixture.NewContext();

        var both = await Task.WhenAll(
            fixture.NewPool(db1).ClaimAsync(ServerType.Competitive, matchId: Match1),
            fixture.NewPool(db2).ClaimAsync(ServerType.Competitive, matchId: Match2));

        // the loser gets null, not the same server: matchmaking must wait, not double-book
        Assert.Single(both.Where(s => s is not null));
    }

    [Theory]
    [InlineData(ServerStatus.Offline)]   // not heard from
    [InlineData(ServerStatus.Hosting)]   // busy
    public async Task Never_claims_a_server_that_is_not_idle(ServerStatus status)
    {
        await fixture.ResetServersAsync();
        await fixture.AddServerAsync("busy", status);

        await using var db = fixture.NewContext();
        Assert.Null(await fixture.NewPool(db).ClaimAsync(ServerType.Competitive, matchId: Match1));
    }

    [Fact]
    public async Task Never_claims_a_disabled_server()
    {
        await fixture.ResetServersAsync();
        await fixture.AddServerAsync("off", enabled: false);

        await using var db = fixture.NewContext();
        Assert.Null(await fixture.NewPool(db).ClaimAsync(ServerType.Competitive, matchId: Match1));
    }

    /// Idle but silent for too long: the process may be gone without saying so.
    [Fact]
    public async Task Never_claims_a_server_that_stopped_talking()
    {
        await fixture.ResetServersAsync();
        await fixture.AddServerAsync("quiet", lastSeen: DateTimeOffset.UtcNow - ServerPool.Silence * 2);

        await using var db = fixture.NewContext();
        Assert.Null(await fixture.NewPool(db).ClaimAsync(ServerType.Competitive, matchId: Match1));
    }

    [Fact]
    public async Task Releasing_puts_it_back()
    {
        await fixture.ResetServersAsync();
        var server = await fixture.AddServerAsync("recycled");

        await using var db = fixture.NewContext();
        var pool = fixture.NewPool(db);

        await pool.ClaimAsync(ServerType.Competitive, matchId: Match1);
        await pool.ReleaseAsync(server.Id, Match1);

        await using var check = fixture.NewContext();
        var after = await check.Servers.SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Idle, after.Status);
        Assert.Null(after.CurrentMatchId);
        Assert.Null(after.LeaseUntil);

        // and it can be claimed again
        await using var db2 = fixture.NewContext();
        Assert.NotNull(await fixture.NewPool(db2).ClaimAsync(ServerType.Competitive, matchId: Match2));
    }

    /* A release that arrives after the pool has moved on.

       The lease on match 1 ran out, the sweep took the server back, and match 2
       claimed it. Whoever was finishing with match 1 (a series_end, a start that
       failed) still thinks it holds the server; releasing by server id alone
       would put match 2's server back in the pool, ready to be handed out twice. */
    [Fact]
    public async Task A_late_release_leaves_the_next_match_its_server()
    {
        await fixture.ResetServersAsync();
        var server = await fixture.AddServerAsync("moved-on");

        // a context each, as the claim, the sweep and the next claim are in the app
        await using (var db = fixture.NewContext())
        {
            Assert.NotNull(await fixture.NewPool(db).ClaimAsync(ServerType.Competitive, matchId: Match1));
        }
        await using (var sweep = fixture.NewContext())
        {
            await sweep.Servers.Where(s => s.Id == server.Id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.LeaseUntil, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1)));
            Assert.Equal(1, (await fixture.NewPool(sweep).SweepAsync()).reclaimed);
        }
        await using (var db = fixture.NewContext())
        {
            Assert.NotNull(await fixture.NewPool(db).ClaimAsync(ServerType.Competitive, matchId: Match2));
        }

        await using var late = fixture.NewContext();
        await fixture.NewPool(late).ReleaseAsync(server.Id, Match1);

        await using var check = fixture.NewContext();
        var after = await check.Servers.SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Reserved, after.Status);
        Assert.Equal(Match2, after.CurrentMatchId);
        Assert.NotNull(after.LeaseUntil);
    }

    /* A server crashes mid-match and nobody ever reports the result. Without the
       sweep it stays Hosting forever and silently leaves the pool. */
    [Fact]
    public async Task Sweep_reclaims_a_server_whose_lease_ran_out()
    {
        await fixture.ResetServersAsync();
        var server = await fixture.AddServerAsync("stuck", ServerStatus.Hosting);

        await using (var setup = fixture.NewContext())
        {
            var stuck = await setup.Servers.SingleAsync(s => s.Id == server.Id);
            stuck.CurrentMatchId = null;                                   // no real match row needed
            stuck.LeaseUntil = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1);
            await setup.SaveChangesAsync();
        }

        await using var db = fixture.NewContext();
        var (reclaimed, _) = await fixture.NewPool(db).SweepAsync();

        Assert.Equal(1, reclaimed);

        await using var check = fixture.NewContext();
        var after = await check.Servers.SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Idle, after.Status);
        Assert.Null(after.LeaseUntil);
    }

    [Fact]
    public async Task Sweep_marks_silent_servers_offline()
    {
        await fixture.ResetServersAsync();
        await fixture.AddServerAsync("gone", lastSeen: DateTimeOffset.UtcNow - ServerPool.Silence * 2);
        await fixture.AddServerAsync("here");

        await using var db = fixture.NewContext();
        var (_, offline) = await fixture.NewPool(db).SweepAsync();

        Assert.Equal(1, offline);

        await using var check = fixture.NewContext();
        Assert.Equal(ServerStatus.Offline, (await check.Servers.SingleAsync(s => s.Name == "gone")).Status);
        Assert.Equal(ServerStatus.Idle, (await check.Servers.SingleAsync(s => s.Name == "here")).Status);
    }

    /// A match in progress is judged by its lease, not by how chatty it is.
    [Fact]
    public async Task Sweep_leaves_a_live_match_alone()
    {
        await fixture.ResetServersAsync();
        var server = await fixture.AddServerAsync("playing", ServerStatus.Hosting,
                                                  lastSeen: DateTimeOffset.UtcNow - ServerPool.Silence * 2);

        await using (var setup = fixture.NewContext())
        {
            var playing = await setup.Servers.SingleAsync(s => s.Id == server.Id);
            playing.LeaseUntil = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30);
            await setup.SaveChangesAsync();
        }

        await using var db = fixture.NewContext();
        await fixture.NewPool(db).SweepAsync();

        await using var check = fixture.NewContext();
        Assert.Equal(ServerStatus.Hosting, (await check.Servers.SingleAsync(s => s.Id == server.Id)).Status);
    }

    /* The sweep read a lease that had run out, and going_live renewed it before
       the sweep wrote. Writing what it read would put a live match's server back
       in the pool, ready to be handed to a second match.

       Deterministic rather than lucky: the renewal is held uncommitted, so the
       sweep's read sees the expired row and its write queues behind the renewal's
       lock; only once Postgres shows it waiting does the renewal commit. */
    [Fact]
    public async Task Sweep_leaves_a_lease_renewed_while_it_ran()
    {
        await fixture.ResetServersAsync();
        var server = await fixture.AddServerAsync("renewed", ServerStatus.Reserved);

        await using (var setup = fixture.NewContext())
        {
            await setup.Servers.Where(s => s.Id == server.Id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.CurrentMatchId, Match1)
                .SetProperty(x => x.LeaseUntil, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1)));
        }

        await using var renew = fixture.NewContext();
        await using var tx = await renew.Database.BeginTransactionAsync();
        await renew.Servers.Where(s => s.Id == server.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, ServerStatus.Hosting)
            .SetProperty(x => x.LeaseUntil, DateTimeOffset.UtcNow + ServerPool.MatchLease));

        await using var db = fixture.NewContext();
        var sweep = fixture.NewPool(db).SweepAsync();
        await WaitForALockWaitAsync();
        await tx.CommitAsync();
        var (reclaimed, _) = await sweep;

        Assert.Equal(0, reclaimed);
        await using var check = fixture.NewContext();
        var after = await check.Servers.SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Hosting, after.Status);
        Assert.Equal(Match1, after.CurrentMatchId);
        Assert.True(after.LeaseUntil > DateTimeOffset.UtcNow);
    }

    /* The health check pings servers one at a time, and a ping that does not
       answer takes half a minute of retries. A match can claim the server in that
       time, and whatever the ping then says, the claim must stand: the check
       judged a free server, and this one no longer is.

       Offline then answering is the same race the other way round: a heartbeat
       brings the server back, a match claims it, and the check's "it answered, so
       Idle" must not land on the claim either. */
    [Theory]
    [InlineData(ServerStatus.Idle, false)]
    [InlineData(ServerStatus.Idle, true)]
    [InlineData(ServerStatus.Offline, true)]
    public async Task A_claim_made_during_a_health_check_survives_it(ServerStatus checkedAs, bool answers)
    {
        await fixture.ResetServersAsync();
        var hold = new TaskCompletionSource();
        using var fake = new RconTests.FakeRconServer([], acceptPassword: answers, hold.Task);
        var server = await AddPingableServerAsync("racing", checkedAs, fake.Port);

        await using var checkDb = fixture.NewContext();
        var check = fixture.NewPool(checkDb).CheckAsync();
        await fake.Reached;   // the check has read the server and is waiting on its reply

        // what a heartbeat does to an Offline server, since only an Idle one can be claimed
        await using (var heartbeat = fixture.NewContext())
        {
            await heartbeat.Servers.Where(s => s.Id == server.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ServerStatus.Idle));
        }
        await using var claimDb = fixture.NewContext();
        Assert.NotNull(await fixture.NewPool(claimDb).ClaimAsync(ServerType.Competitive, Match1, server.Id));

        hold.SetResult();
        await check;

        await using var verify = fixture.NewContext();
        var after = await verify.Servers.SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Reserved, after.Status);
        Assert.Equal(Match1, after.CurrentMatchId);
        Assert.True(after.LeaseUntil > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task An_offline_server_that_answers_becomes_idle()
    {
        await fixture.ResetServersAsync();
        using var fake = new RconTests.FakeRconServer([], acceptPassword: true);
        var server = await AddPingableServerAsync("back", ServerStatus.Offline, fake.Port,
                                                  lastSeen: DateTimeOffset.UtcNow - TimeSpan.FromHours(1));

        await using var db = fixture.NewContext();
        Assert.Equal(1, await fixture.NewPool(db).CheckAsync());

        await using var check = fixture.NewContext();
        var after = await check.Servers.SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Idle, after.Status);
        Assert.True(after.LastSeenAt > DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task An_idle_server_that_stops_answering_goes_offline()
    {
        await fixture.ResetServersAsync();
        using var fake = new RconTests.FakeRconServer([], acceptPassword: false);
        var server = await AddPingableServerAsync("gone", ServerStatus.Idle, fake.Port);

        await using var db = fixture.NewContext();
        Assert.Equal(1, await fixture.NewPool(db).CheckAsync());

        await using var check = fixture.NewContext();
        Assert.Equal(ServerStatus.Offline, (await check.Servers.SingleAsync(s => s.Id == server.Id)).Status);
    }

    [Fact]
    public async Task A_heartbeat_brings_an_offline_server_back()
    {
        await fixture.ResetServersAsync();
        var server = await fixture.AddServerAsync("back", ServerStatus.Offline,
                                                  lastSeen: DateTimeOffset.UtcNow - TimeSpan.FromHours(1),
                                                  token: "back-token");

        await using var db = fixture.NewContext();
        var answer = await HeartbeatAsync(db, "back-token");

        var body = Assert.IsType<ServersController.HeartbeatResponse>(Assert.IsType<OkObjectResult>(answer).Value);
        Assert.Equal("Idle", body.Status);
        Assert.Null(body.MatchId);

        await using var check = fixture.NewContext();
        var after = await check.Servers.SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Idle, after.Status);
        Assert.True(after.LastSeenAt > DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));
    }

    /* The heartbeat read the server Offline, and before it wrote, the health
       check found it answering and a match claimed it. Writing "Idle" on the
       strength of that read would leave a reserved server claimable a second time.

       Deterministic the same way as the sweep's race: the claim is held
       uncommitted, so the heartbeat reads Offline and its write queues behind the
       claim's lock; only once Postgres shows it waiting does the claim commit. */
    [Fact]
    public async Task A_heartbeat_cannot_undo_a_claim()
    {
        await fixture.ResetServersAsync();
        var server = await fixture.AddServerAsync("racing", ServerStatus.Offline, token: "racing-token");

        await using var claim = fixture.NewContext();
        await using var tx = await claim.Database.BeginTransactionAsync();
        await claim.Servers.Where(s => s.Id == server.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, ServerStatus.Reserved)
            .SetProperty(x => x.CurrentMatchId, Match1)
            .SetProperty(x => x.LeaseUntil, DateTimeOffset.UtcNow + ServerPool.ReserveLease));

        await using var db = fixture.NewContext();
        var heartbeat = HeartbeatAsync(db, "racing-token");
        await WaitForALockWaitAsync();
        await tx.CommitAsync();
        var answer = await heartbeat;

        // and it tells the server what it is actually doing now
        var body = Assert.IsType<ServersController.HeartbeatResponse>(Assert.IsType<OkObjectResult>(answer).Value);
        Assert.Equal("Reserved", body.Status);
        Assert.Equal(Match1, body.MatchId);

        await using var check = fixture.NewContext();
        var after = await check.Servers.SingleAsync(s => s.Id == server.Id);
        Assert.Equal(ServerStatus.Reserved, after.Status);
        Assert.Equal(Match1, after.CurrentMatchId);
        Assert.True(after.LastSeenAt > DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));
    }

    /// POST /api/servers/heartbeat, called as the holder of `token`.
    private static async Task<IActionResult> HeartbeatAsync(FlickedDbContext db, string token)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers[ServerAuth.Header] = token;
        var controller = new ServersController(db, new ServerAuth(db, new HttpContextAccessor { HttpContext = http }),
                                               NullLogger<ServersController>.Instance);
        return await controller.Heartbeat(CancellationToken.None);
    }

    /// A server whose RCON is the fake on `port`, so the health check really pings it.
    private async Task<GameServer> AddPingableServerAsync(string name, ServerStatus status, int port,
                                                          DateTimeOffset? lastSeen = null)
    {
        var server = await fixture.AddServerAsync(name, status, lastSeen);
        await using var db = fixture.NewContext();
        await db.Servers.Where(s => s.Id == server.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Host, "127.0.0.1")
            .SetProperty(x => x.Port, port)
            .SetProperty(x => x.RconPasswordEncrypted, fixture.ServerSecrets.Encrypt("secret")));
        return server;
    }

    /// Until some connection to the test database is blocked waiting on a row lock.
    private async Task WaitForALockWaitAsync()
    {
        await using var db = fixture.NewContext();
        for (var i = 0; i < 500; i++)
        {
            var waiting = await db.Database.SqlQueryRaw<int>("""
                SELECT count(*)::int AS "Value" FROM pg_stat_activity
                WHERE datname = 'flicked_test' AND wait_event_type = 'Lock'
                """).SingleAsync();
            if (waiting > 0) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Nothing ever waited on the lock.");
    }
}
