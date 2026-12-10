using Flicked.Api.Controllers;
using Flicked.Api.Data;
using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flicked.Api.Tests;

/* Ending a match by hand, rather than waiting for its deadline.

   Before this, a stuck match could hold ten people for up to ninety minutes,
   an admin could only watch, and a player who had accepted had no way back out
   short of the timeout. An admin can now cancel any match that has not ended,
   and a player can leave one that is not live yet, which is a decline arriving
   late: the others go back to the queue, the leaver's party does not.

   Against a real database like the rest of the suite, because the claim on the
   match row is what decides a cancel racing the janitor. */
[Collection("pool")]
public class CancelAndLeaveMatchTests(PoolFixture fixture)
{
    private async Task ResetAsync()
    {
        await fixture.ResetServersAsync();       // servers point at matches, so they go first
        await fixture.ResetMatchmakingAsync();
    }

    /* Ten players in a match that has got as far as `status`, everyone accepted
       and voted. The first two are one party, led by the first; everyone else is a
       party of one. */
    private async Task<(Match Match, List<Player> Players, Party Pair)> MatchAsync(
        MatchStatus status, TimeSpan? since = null, bool ready = false)
    {
        var players = await fixture.AddPlayersAsync(10, rating: 1500);
        var pair = await fixture.AddPartyAsync(players[..2]);
        foreach (var player in players.Skip(2)) await fixture.AddPartyAsync([player]);

        var now = DateTimeOffset.UtcNow;
        await using var db = fixture.NewContext();
        var match = new Match
        {
            Map = status is MatchStatus.Accepting or MatchStatus.Voting ? "" : "de_mirage",
            Status = status,
            PlayedAt = now - (since ?? TimeSpan.Zero),
            ServerReadyAt = ready ? now : null,
            Players = players
                .Select((p, i) => new MatchPlayer { PlayerId = p.Id, Team = i % 2, AcceptedAt = now })
                .ToList(),
        };
        db.Matches.Add(match);
        await db.SaveChangesAsync();
        return (match, players, pair);
    }

    /// A server holding this match, the way a claim (and going_live) leaves it.
    private async Task<GameServer> HoldingAsync(int matchId, ServerStatus status)
    {
        var added = await fixture.AddServerAsync("held");
        await using var db = fixture.NewContext();
        var row = await db.Servers.SingleAsync(s => s.Id == added.Id);
        row.Status = status;
        row.CurrentMatchId = matchId;
        row.LeaseUntil = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1);
        await db.SaveChangesAsync();
        return row;
    }

    private async Task<MatchStatus> StatusAsync(int matchId)
    {
        await using var db = fixture.NewContext();
        return (await db.Matches.SingleAsync(m => m.Id == matchId)).Status;
    }

    private async Task AssertReleasedAsync(int serverId)
    {
        await using var db = fixture.NewContext();
        var server = await db.Servers.SingleAsync(s => s.Id == serverId);
        Assert.Equal(ServerStatus.Idle, server.Status);
        Assert.Null(server.CurrentMatchId);
        Assert.Null(server.LeaseUntil);
    }

    private async Task<List<int>> QueuedPartiesAsync()
    {
        await using var db = fixture.NewContext();
        return await db.Queue.Select(q => q.PartyId).ToListAsync();
    }

    /* The dashboard's Cancel match button, pressed by an admin or, with
       `admin: false`, by somebody who is not one. Built by hand like
       AdminStartMatchTests: the controller is the thing under test. */
    private async Task<IActionResult> AdminCancelAsync(int matchId, bool admin = true)
    {
        await using var db = fixture.NewContext();
        var token = Guid.NewGuid().ToString();
        var player = new Player(0, $"test-{Guid.NewGuid():N}"[..12], 1500, 0, 0) { IsAdmin = admin };
        db.Players.Add(player);
        await db.SaveChangesAsync();
        db.Sessions.Add(new Session
        {
            PlayerId = player.Id,
            TokenHash = Secrets.Hash(token),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        await db.SaveChangesAsync();

        var http = new DefaultHttpContext();
        http.Request.Headers.Authorization = $"Bearer {token}";

        var controller = new AdminMatchesController(
            db,
            new CurrentPlayer(db, new HttpContextAccessor { HttpContext = http }),
            new Matchmaker(db, NullLogger<Matchmaker>.Instance),
            NullLogger<AdminMatchesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        return await controller.Cancel(matchId, CancellationToken.None);
    }

    /// The launcher's Leave match button, pressed by `player`.
    private async Task<IActionResult> LeaveAsync(Player player)
    {
        await using var db = fixture.NewContext();
        var queue = await fixture.QueueAsAsync(db, player);
        return await queue.LeaveMatch(CancellationToken.None);
    }

    private async Task<IActionResult> JoinAsync(Player player)
    {
        await using var db = fixture.NewContext();
        var queue = await fixture.QueueAsAsync(db, player);
        return await queue.Join(new QueueController.JoinRequest("Competitive"), CancellationToken.None);
    }

    /* Every state that has not ended can be cancelled, and the result is the same
       each time: cancelled, server back in the pool, nobody requeued, and every
       player free to queue again on their own. */
    [Theory]
    [InlineData(MatchStatus.Accepting)]
    [InlineData(MatchStatus.Voting)]
    [InlineData(MatchStatus.Pending)]
    [InlineData(MatchStatus.Live)]
    public async Task An_admin_can_cancel_a_match_that_has_not_ended(MatchStatus status)
    {
        await ResetAsync();
        var (match, players, _) = await MatchAsync(status, ready: status == MatchStatus.Pending);
        var server = status is MatchStatus.Pending or MatchStatus.Live
            ? await HoldingAsync(match.Id, status == MatchStatus.Live ? ServerStatus.Hosting : ServerStatus.Reserved)
            : null;

        Assert.IsType<NoContentResult>(await AdminCancelAsync(match.Id));

        Assert.Equal(MatchStatus.Cancelled, await StatusAsync(match.Id));
        if (server is not null) await AssertReleasedAsync(server.Id);
        Assert.Empty(await QueuedPartiesAsync());
        Assert.All(await fixture.RatedAsync(match.Id), r => Assert.Equal((1500, 0, 0, 0), r));

        Assert.IsType<OkObjectResult>(await JoinAsync(players[5]));
    }

    /* A match that already ended is left as it is. A finished one was rated, and
       cancelling it would leave ratings standing on a match the history calls
       void. */
    [Theory]
    [InlineData(MatchStatus.Finished)]
    [InlineData(MatchStatus.Cancelled)]
    public async Task An_admin_cannot_cancel_a_match_that_already_ended(MatchStatus status)
    {
        await ResetAsync();
        var (match, _, _) = await MatchAsync(status);

        Assert.IsType<ConflictObjectResult>(await AdminCancelAsync(match.Id));
        Assert.Equal(status, await StatusAsync(match.Id));
    }

    [Fact]
    public async Task Only_an_admin_can_cancel_a_match()
    {
        await ResetAsync();
        var (match, _, _) = await MatchAsync(MatchStatus.Live);

        var answer = Assert.IsType<ObjectResult>(await AdminCancelAsync(match.Id, admin: false));
        Assert.Equal(StatusCodes.Status403Forbidden, answer.StatusCode);
        Assert.Equal(MatchStatus.Live, await StatusAsync(match.Id));
    }

    [Fact]
    public async Task Cancelling_a_match_that_does_not_exist_is_not_found()
    {
        await ResetAsync();
        Assert.IsType<NotFoundObjectResult>(await AdminCancelAsync(int.MaxValue));
    }

    /* A match halfway onto a server is not cancelled underneath the start: the
       start would carry on and leave a server loaded for a match that is gone.
       The admin is told to try again, which takes a moment. */
    [Fact]
    public async Task A_match_being_started_is_not_cancelled_until_the_start_is_done()
    {
        await ResetAsync();
        var (match, _, _) = await MatchAsync(MatchStatus.Pending);

        Assert.True(MatchmakerJanitor.Starting.TryAdd(match.Id, 0));
        try
        {
            var refused = Assert.IsType<ConflictObjectResult>(await AdminCancelAsync(match.Id));
            Assert.Contains("being started", Assert.IsType<string>(refused.Value));
            Assert.Equal(MatchStatus.Pending, await StatusAsync(match.Id));
        }
        finally
        {
            MatchmakerJanitor.Starting.TryRemove(match.Id, out _);
        }

        Assert.IsType<NoContentResult>(await AdminCancelAsync(match.Id));
    }

    /* Leaving after accepting is a decline that arrives late. The match is off
       for everyone; the eight solos go back to the front of the queue, because
       they did nothing wrong; the leaver's party of two does not, because one of
       them has just said they do not want this match. A server the match held is
       let go with it. Accepting is included because a leave that lands there is
       simply a decline. */
    [Theory]
    [InlineData(MatchStatus.Accepting)]
    [InlineData(MatchStatus.Voting)]
    [InlineData(MatchStatus.Pending)]
    public async Task Leaving_before_live_cancels_and_requeues_everyone_but_the_leavers_party(MatchStatus status)
    {
        await ResetAsync();
        var (match, players, pair) = await MatchAsync(status, ready: status == MatchStatus.Pending);
        var server = status == MatchStatus.Pending ? await HoldingAsync(match.Id, ServerStatus.Reserved) : null;

        Assert.IsType<OkObjectResult>(await LeaveAsync(players[1]));    // the pair's other member, not its leader

        Assert.Equal(MatchStatus.Cancelled, await StatusAsync(match.Id));
        if (server is not null) await AssertReleasedAsync(server.Id);

        var waiting = await QueuedPartiesAsync();
        Assert.Equal(8, waiting.Count);
        Assert.DoesNotContain(pair.Id, waiting);

        // and they can queue again themselves, once they want to
        Assert.IsType<OkObjectResult>(await JoinAsync(players[0]));
    }

    /* Live is a game being played. One player's click does not end it for nine
       others; the answer says who can. */
    [Fact]
    public async Task Leaving_a_live_match_is_refused()
    {
        await ResetAsync();
        var (match, players, _) = await MatchAsync(MatchStatus.Live);
        var server = await HoldingAsync(match.Id, ServerStatus.Hosting);

        var refused = Assert.IsType<ConflictObjectResult>(await LeaveAsync(players[3]));
        Assert.Contains("admin", Assert.IsType<string>(refused.Value));

        Assert.Equal(MatchStatus.Live, await StatusAsync(match.Id));
        await using var db = fixture.NewContext();
        Assert.Equal(match.Id, (await db.Servers.SingleAsync(s => s.Id == server.Id)).CurrentMatchId);
        Assert.Empty(await QueuedPartiesAsync());
    }

    [Fact]
    public async Task Leaving_when_not_in_a_match_is_not_found()
    {
        await ResetAsync();
        var players = await fixture.AddPlayersAsync(1, rating: 1500);
        Assert.IsType<NotFoundObjectResult>(await LeaveAsync(players[0]));
    }

    /* A leave and the janitor's own cancel reaching one match together: Pending
       with no server for longer than ServerWindow, which the janitor cancels and
       requeues everyone for. Exactly one of them happens. If the leave won, the
       leaver's party stays out; if the janitor did, everyone is back and the
       leave was refused. Either way the match is cancelled once and its server
       released. Run a few times because which one wins depends on timing. */
    [Fact]
    public async Task A_leave_racing_the_janitors_cancel_leaves_one_consistent_outcome()
    {
        for (var round = 0; round < 5; round++)
        {
            await ResetAsync();
            var (match, players, pair) = await MatchAsync(MatchStatus.Pending,
                since: Matchmaker.ServerWindow + TimeSpan.FromSeconds(10));
            var server = await HoldingAsync(match.Id, ServerStatus.Reserved);

            await using var janitorDb = fixture.NewContext();
            var left = Task.Run(() => LeaveAsync(players[0]));
            var advanced = Task.Run(() => new Matchmaker(janitorDb, NullLogger<Matchmaker>.Instance).AdvancePhasesAsync());
            await Task.WhenAll(left, advanced);
            var answer = await left;

            /* The janitor passes over a match the leave holds the Starting entry
               for, and a leave that finds the janitor holding it is refused, so a
               pass may end with nothing done: the next one settles it, as it would
               in production two seconds later. */
            if (await StatusAsync(match.Id) == MatchStatus.Pending)
            {
                await using var again = fixture.NewContext();
                await new Matchmaker(again, NullLogger<Matchmaker>.Instance).AdvancePhasesAsync();
            }

            Assert.Equal(MatchStatus.Cancelled, await StatusAsync(match.Id));
            await AssertReleasedAsync(server.Id);

            var waiting = await QueuedPartiesAsync();
            if (answer is OkObjectResult)
            {
                Assert.Equal(8, waiting.Count);
                Assert.DoesNotContain(pair.Id, waiting);
            }
            else
            {
                Assert.True(answer is ConflictObjectResult or NotFoundObjectResult,
                            $"the leave answered {answer.GetType().Name}");
                Assert.Equal(9, waiting.Count);     // the pair and the eight solos, everyone
                Assert.Contains(pair.Id, waiting);
            }
        }
    }
}
