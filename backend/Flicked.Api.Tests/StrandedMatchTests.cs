using Flicked.Api.Controllers;
using Flicked.Api.Data;
using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flicked.Api.Tests;

/* Matches that cannot finish on their own.

   A match waiting for a server that never comes, one nobody connects to, and one
   whose result MatchZy never sent all used to sit where they were forever. The
   pool took its server back when the lease ran out, but the match itself stayed
   Pending or Live, and everybody in it was refused the queue for being "already
   in a match". Each case here is cancelled at its own deadline and not before.

   Against a real database like the rest of the suite: what matters is the rows
   left behind, and whether the players are free to queue again. */
[Collection("pool")]
public class StrandedMatchTests(PoolFixture fixture)
{
    private Matchmaker NewMatchmaker(FlickedDbContext db) => new(db, NullLogger<Matchmaker>.Instance);

    private async Task ResetAsync()
    {
        await fixture.ResetServersAsync();       // servers point at matches, so they go first
        await fixture.ResetMatchmakingAsync();
    }

    /* Ten players, each a party of one, in a match that has got as far as `status`:
       everyone accepted and voted. `since` is how long ago that phase began, and
       `readyFor` how long ago the server said it was on the map, if it did. */
    private async Task<(Match Match, List<Player> Players)> MatchAsync(
        MatchStatus status, TimeSpan since, TimeSpan? readyFor = null, int? serverId = null)
    {
        var players = await fixture.AddPlayersAsync(10, rating: 1500);
        foreach (var player in players) await fixture.AddPartyAsync([player]);

        var now = DateTimeOffset.UtcNow;
        await using var db = fixture.NewContext();
        var match = new Match
        {
            Map = "de_mirage",
            Status = status,
            PlayedAt = now - since,
            ServerReadyAt = now - readyFor,
            ServerId = serverId,
            Players = players
                .Select((p, i) => new MatchPlayer { PlayerId = p.Id, Team = i % 2, AcceptedAt = now, MapVote = "de_mirage" })
                .ToList(),
        };
        db.Matches.Add(match);
        await db.SaveChangesAsync();
        return (match, players);
    }

    /// A server holding this match, the way a claim (and going_live) leaves it.
    private async Task<GameServer> HoldingAsync(GameServer server, int matchId, ServerStatus status)
    {
        await using var db = fixture.NewContext();
        var row = await db.Servers.SingleAsync(s => s.Id == server.Id);
        row.Status = status;
        row.CurrentMatchId = matchId;
        row.LeaseUntil = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1);
        await db.SaveChangesAsync();
        return row;
    }

    private async Task<int> AdvanceAsync()
    {
        await using var db = fixture.NewContext();
        var (cancelled, _) = await NewMatchmaker(db).AdvancePhasesAsync();
        return cancelled;
    }

    private async Task<Match> ReadAsync(int matchId)
    {
        await using var db = fixture.NewContext();
        return await db.Matches.SingleAsync(m => m.Id == matchId);
    }

    private async Task<GameServer> ServerAsync(int id)
    {
        await using var db = fixture.NewContext();
        return await db.Servers.SingleAsync(s => s.Id == id);
    }

    private async Task<int> QueuedAsync()
    {
        await using var db = fixture.NewContext();
        return await db.Queue.CountAsync();
    }

    /// What the launcher's Find match button gets back for this player.
    private async Task<IActionResult> JoinAsync(Player player)
    {
        await using var db = fixture.NewContext();
        var queue = await fixture.QueueAsAsync(db, player);
        return await queue.Join(new QueueController.JoinRequest("Competitive"), CancellationToken.None);
    }

    /* No server free. Waiting out a busy moment is right, so nothing happens
       inside the window; past it, everyone goes back to the queue, because none
       of them did anything wrong. A server the match was holding from an
       interrupted start is let go with it. */
    [Fact]
    public async Task A_match_no_server_was_found_for_is_cancelled_after_the_window_and_everyone_requeues()
    {
        await ResetAsync();
        var (match, _) = await MatchAsync(MatchStatus.Pending, since: Matchmaker.ServerWindow - TimeSpan.FromSeconds(10));
        var held = await HoldingAsync(await fixture.AddServerAsync("held"), match.Id, ServerStatus.Reserved);

        Assert.Equal(0, await AdvanceAsync());
        Assert.Equal(MatchStatus.Pending, (await ReadAsync(match.Id)).Status);
        Assert.Equal(0, await QueuedAsync());

        await fixture.AgeMatchAsync(match.Id, TimeSpan.FromSeconds(20));

        Assert.Equal(1, await AdvanceAsync());
        Assert.Equal(MatchStatus.Cancelled, (await ReadAsync(match.Id)).Status);
        Assert.Equal(10, await QueuedAsync());

        var server = await ServerAsync(held.Id);
        Assert.Equal(ServerStatus.Idle, server.Status);
        Assert.Null(server.CurrentMatchId);
    }

    /* The server is on the map and nobody went live. Twenty minutes is the reserve
       lease, which already decided the server's fate; the match now follows it.
       Nobody is requeued: ten people who never connected are most likely not at
       their keyboards, and a match offered to them would only time out again.
       They are free to queue themselves. */
    [Fact]
    public async Task A_match_nobody_connected_to_is_cancelled_with_the_reserve_lease_and_nobody_requeues()
    {
        await ResetAsync();
        var (match, players) = await MatchAsync(MatchStatus.Pending, since: ServerPool.ReserveLease,
                                                readyFor: ServerPool.ReserveLease - TimeSpan.FromMinutes(1));
        var held = await HoldingAsync(await fixture.AddServerAsync("ready"), match.Id, ServerStatus.Reserved);

        Assert.Equal(0, await AdvanceAsync());
        Assert.Equal(MatchStatus.Pending, (await ReadAsync(match.Id)).Status);
        Assert.IsType<ConflictObjectResult>(await JoinAsync(players[0]));     // still "in a match"

        await using (var db = fixture.NewContext())
        {
            var row = await db.Matches.SingleAsync(m => m.Id == match.Id);
            row.ServerReadyAt -= TimeSpan.FromMinutes(2);
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await AdvanceAsync());
        Assert.Equal(MatchStatus.Cancelled, (await ReadAsync(match.Id)).Status);
        Assert.Equal(0, await QueuedAsync());
        Assert.Equal(ServerStatus.Idle, (await ServerAsync(held.Id)).Status);

        Assert.IsType<OkObjectResult>(await JoinAsync(players[0]));
    }

    /* Live, and the result never came: MatchZy does not retry, so one lost
       series_end is enough. Past the match lease, which is longer than any real
       match, it is cancelled with nobody rated, because there is no result to rate
       on, and everybody in it can play again. */
    [Fact]
    public async Task A_live_match_whose_result_never_came_is_cancelled_with_the_match_lease_unrated()
    {
        await ResetAsync();
        var (match, players) = await MatchAsync(MatchStatus.Live, since: ServerPool.MatchLease - TimeSpan.FromMinutes(1));
        var host = await HoldingAsync(await fixture.AddServerAsync("host"), match.Id, ServerStatus.Hosting);

        Assert.Equal(0, await AdvanceAsync());
        Assert.Equal(MatchStatus.Live, (await ReadAsync(match.Id)).Status);
        Assert.IsType<ConflictObjectResult>(await JoinAsync(players[0]));

        await fixture.AgeMatchAsync(match.Id, TimeSpan.FromMinutes(2));

        Assert.Equal(1, await AdvanceAsync());
        Assert.Equal(MatchStatus.Cancelled, (await ReadAsync(match.Id)).Status);
        Assert.Equal(0, await QueuedAsync());
        Assert.Equal(ServerStatus.Idle, (await ServerAsync(host.Id)).Status);
        Assert.All(await fixture.RatedAsync(match.Id), r => Assert.Equal((1500, 0, 0, 0), r));

        Assert.IsType<OkObjectResult>(await JoinAsync(players[0]));
    }

    /* The chosen behaviour for a result that arrives after the cancel: it counts.

       The match was only cancelled because nothing had been heard; a real score
       arriving later means it was played, so it is finished and rated like any
       other, exactly once. Throwing a genuine result away to keep a timeout's
       guess would be the worse mistake. */
    [Fact]
    public async Task A_result_arriving_after_the_lease_cancelled_the_match_still_finishes_and_rates_it()
    {
        await ResetAsync();
        var token = Guid.NewGuid().ToString();
        var server = await fixture.AddServerAsync("slow", token: token);
        var (match, _) = await MatchAsync(MatchStatus.Live, since: ServerPool.MatchLease + TimeSpan.FromMinutes(1),
                                          serverId: server.Id);
        await HoldingAsync(server, match.Id, ServerStatus.Hosting);

        Assert.Equal(1, await AdvanceAsync());
        Assert.Equal(MatchStatus.Cancelled, (await ReadAsync(match.Id)).Status);

        await ReportAsync(token, new MatchZyEvent
        {
            Event = "series_end",
            MatchId = match.Id.ToString(),
            Team1SeriesScore = 1,
            Team2SeriesScore = 0,
        });

        var finished = await ReadAsync(match.Id);
        Assert.Equal(MatchStatus.Finished, finished.Status);
        Assert.Equal((1, 0), (finished.ScoreA, finished.ScoreB));

        var rated = await fixture.RatedAsync(match.Id);
        Assert.Equal(5, rated.Sum(r => r.Wins));
        Assert.Equal(5, rated.Sum(r => r.Losses));
    }

    /* The other order, at the same instant: the result and the lease reaching the
       match together. Whichever lands first, the result stands and is rated once:
       the cancel only applies to a match that is still Live, and finishing only
       needs one that is not finished yet. */
    [Fact]
    public async Task A_result_racing_the_lease_is_finished_and_rated_once()
    {
        await ResetAsync();
        var (match, _) = await MatchAsync(MatchStatus.Live, since: ServerPool.MatchLease + TimeSpan.FromMinutes(1));

        await using var resultsDb = fixture.NewContext();
        await using var janitorDb = fixture.NewContext();
        var copy = await resultsDb.Matches.SingleAsync(m => m.Id == match.Id);

        await Task.WhenAll(
            Task.Run(() => fixture.NewResults(resultsDb).FinishAsync(copy, 13, 7)),
            Task.Run(() => NewMatchmaker(janitorDb).AdvancePhasesAsync()));

        Assert.Equal(MatchStatus.Finished, (await ReadAsync(match.Id)).Status);
        var rated = await fixture.RatedAsync(match.Id);
        Assert.Equal(5, rated.Sum(r => r.Wins));
        Assert.Equal(5, rated.Sum(r => r.Losses));
    }

    /* Somebody finally goes live at the very moment the reserve lease runs out.
       Either is a fair outcome; a mixture is not. going_live used to read the
       match and write it back whole, so it could revive a match the cancel had
       just ended, leaving it Live on a server that had been handed back. Run a
       few times because which one wins depends on timing. */
    [Fact]
    public async Task Going_live_racing_the_reserve_lease_leaves_one_consistent_outcome()
    {
        for (var round = 0; round < 5; round++)
        {
            await ResetAsync();
            var token = Guid.NewGuid().ToString();
            var server = await fixture.AddServerAsync("late", token: token);
            var (match, _) = await MatchAsync(MatchStatus.Pending, since: ServerPool.ReserveLease + TimeSpan.FromMinutes(2),
                                              readyFor: ServerPool.ReserveLease + TimeSpan.FromMinutes(1),
                                              serverId: server.Id);
            await HoldingAsync(server, match.Id, ServerStatus.Reserved);

            await Task.WhenAll(
                Task.Run(() => ReportAsync(token, new MatchZyEvent { Event = "going_live", MatchId = match.Id.ToString() })),
                Task.Run(AdvanceAsync));

            var status = (await ReadAsync(match.Id)).Status;
            var after = await ServerAsync(server.Id);

            if (status == MatchStatus.Live)
            {
                Assert.Equal(ServerStatus.Hosting, after.Status);
                Assert.Equal(match.Id, after.CurrentMatchId);
            }
            else
            {
                Assert.Equal(MatchStatus.Cancelled, status);
                Assert.Equal(ServerStatus.Idle, after.Status);
            }
        }
    }

    /* Age alone strands nothing. A match that already ended, however long ago, is
       not touched, so the deadlines above cannot reach back into history. */
    [Fact]
    public async Task Old_finished_and_cancelled_matches_are_left_alone()
    {
        await ResetAsync();
        var (finished, _) = await MatchAsync(MatchStatus.Finished, since: TimeSpan.FromDays(1));
        var (cancelled, _) = await MatchAsync(MatchStatus.Cancelled, since: TimeSpan.FromDays(1));

        Assert.Equal(0, await AdvanceAsync());
        Assert.Equal(MatchStatus.Finished, (await ReadAsync(finished.Id)).Status);
        Assert.Equal(MatchStatus.Cancelled, (await ReadAsync(cancelled.Id)).Status);
        Assert.Equal(0, await QueuedAsync());
    }

    /// The events endpoint, called by the server holding `token`, as in MatchReportsTests.
    private async Task ReportAsync(string token, MatchZyEvent body)
    {
        await using var db = fixture.NewContext();
        var http = new DefaultHttpContext();
        http.Request.Headers[ServerAuth.Header] = token;

        var controller = new MatchServerController(
            db,
            new ServerAuth(db, new HttpContextAccessor { HttpContext = http }),
            fixture.NewPool(db),
            fixture.NewResults(db),
            new ConfigurationBuilder().Build(),
            NullLogger<MatchServerController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        Assert.IsType<OkResult>(await controller.Events(body, CancellationToken.None));
    }
}
