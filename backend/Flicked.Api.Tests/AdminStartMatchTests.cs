using Flicked.Api.Controllers;
using Flicked.Api.Data;
using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Contestant = Flicked.Api.Tests.PoolFixture.Contestant;

namespace Flicked.Api.Tests;

/* The dashboard's Start match button.

   It used to refuse only a Live match, so it would take a Finished one, set it
   back to Pending and send it to a server: a match played again is a match rated
   again, which is the one thing docs/RATING.md says can never happen. It also
   started matches its own way, beside the matchmaker rather than through it, so
   the janitor would claim the same server a moment later and send a second token.

   Against a real database like the rest of the suite, because what matters is
   what was left in the rows afterwards. */
[Collection("pool")]
public class AdminStartMatchTests(PoolFixture fixture)
{
    private static readonly ServerSecrets Passwords = new(DataProtectionProvider.Create("flicked-tests"));

    /* The endpoint, called by a signed-in admin. Built by hand rather than over
       HTTP, like MatchReportsTests: the controller is the thing under test. */
    private async Task<IActionResult> StartAsync(FlickedDbContext db, int serverId, int matchId)
    {
        var token = Guid.NewGuid().ToString();
        var admin = new Player(0, $"test-{Guid.NewGuid():N}"[..12], 1500, 0, 0) { IsAdmin = true };
        db.Players.Add(admin);
        await db.SaveChangesAsync();
        db.Sessions.Add(new Session
        {
            PlayerId = admin.Id,
            TokenHash = Secrets.Hash(token),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });
        await db.SaveChangesAsync();

        var http = new DefaultHttpContext();
        http.Request.Headers.Authorization = $"Bearer {token}";
        var config = new ConfigurationBuilder().Build();
        var rcon = new Rcon(NullLogger<Rcon>.Instance);

        var controller = new AdminServersController(
            db,
            new CurrentPlayer(db, new HttpContextAccessor { HttpContext = http }),
            Passwords,
            fixture.NewPool(db),
            new MatchStarter(db, Passwords, rcon, config, NullLogger<MatchStarter>.Instance),
            NullLogger<AdminServersController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        return await controller.StartMatch(serverId, new AdminServersController.StartMatchRequest(matchId),
                                           CancellationToken.None);
    }

    /* A server whose RCON password can be read, on a port nothing listens on.
       Readable, so nothing stops a start that should have been refused before it
       reaches the network; unreachable, so a start that does get that far fails
       in a few seconds rather than hanging. */
    private async Task<GameServer> ReachableLookingServerAsync(string name)
    {
        var added = await fixture.AddServerAsync(name);
        await using var db = fixture.NewContext();
        var server = await db.Servers.SingleAsync(s => s.Id == added.Id);
        server.Host = "127.0.0.1";
        server.Port = 1;
        server.RconPasswordEncrypted = Passwords.Encrypt("rcon");
        await db.SaveChangesAsync();
        return server;
    }

    private async Task<Match> AddMatchAsync(MatchStatus status, DateTimeOffset? readyAt = null, string? tokenHash = null)
    {
        await using var db = fixture.NewContext();
        var match = new Match
        {
            Map = "de_mirage",
            Status = status,
            PlayedAt = DateTimeOffset.UtcNow,
            ServerReadyAt = readyAt,
            ConfigTokenHash = tokenHash,
        };
        db.Matches.Add(match);
        await db.SaveChangesAsync();
        return match;
    }

    private async Task<Match> MatchAsync(int id)
    {
        await using var db = fixture.NewContext();
        return await db.Matches.SingleAsync(m => m.Id == id);
    }

    private async Task<GameServer> ServerAsync(int id)
    {
        await using var db = fixture.NewContext();
        return await db.Servers.SingleAsync(s => s.Id == id);
    }

    private static string ConflictText(IActionResult answer) =>
        Assert.IsType<string>(Assert.IsType<ConflictObjectResult>(answer).Value);

    private async Task AssertUntouchedAsync(GameServer server)
    {
        var after = await ServerAsync(server.Id);
        Assert.Equal(ServerStatus.Idle, after.Status);
        Assert.Null(after.CurrentMatchId);
    }

    /* The bug. A finished match was rated when it finished; sending it to a
       server again would let a second series_end rate it a second time. */
    [Fact]
    public async Task A_finished_match_cannot_be_started_again()
    {
        await fixture.ResetMatchmakingAsync();
        await fixture.ResetServersAsync();

        var match = await fixture.AddLiveMatchAsync(
            Enumerable.Range(0, 10).Select(i => new Contestant(Rating: 1500, Team: i % 2)).ToArray());
        await using (var db = fixture.NewContext())
        {
            var live = await db.Matches.SingleAsync(m => m.Id == match.Id);
            Assert.True(await fixture.NewResults(db).FinishAsync(live, 13, 7));
        }
        var rated = await fixture.RatedAsync(match.Id);
        var server = await ReachableLookingServerAsync("srv");

        IActionResult answer;
        await using (var db = fixture.NewContext()) answer = await StartAsync(db, server.Id, match.Id);

        // the rows first: they are the harm, the status code is only the message
        var after = await MatchAsync(match.Id);
        Assert.Equal(MatchStatus.Finished, after.Status);
        Assert.Null(after.ConfigTokenHash);
        Assert.Equal(rated, await fixture.RatedAsync(match.Id));
        await AssertUntouchedAsync(server);
        Assert.Contains("finished", ConflictText(answer));
    }

    /* Every other state that is not "waiting for a server" is refused the same
       way. Accepting and Voting matter too: starting one would skip the accept
       and the map vote, and put players who never agreed onto a server. */
    [Theory]
    [InlineData(MatchStatus.Cancelled)]
    [InlineData(MatchStatus.Live)]
    [InlineData(MatchStatus.Accepting)]
    [InlineData(MatchStatus.Voting)]
    public async Task Only_a_match_waiting_for_a_server_can_be_started(MatchStatus status)
    {
        await fixture.ResetMatchmakingAsync();
        await fixture.ResetServersAsync();

        var match = await AddMatchAsync(status);
        var server = await ReachableLookingServerAsync("srv");

        IActionResult answer;
        await using (var db = fixture.NewContext()) answer = await StartAsync(db, server.Id, match.Id);

        var after = await MatchAsync(match.Id);
        Assert.Equal(status, after.Status);
        Assert.Null(after.ConfigTokenHash);
        Assert.Null(after.ServerId);
        await AssertUntouchedAsync(server);
        Assert.IsType<ConflictObjectResult>(answer);
    }

    /* The janitor got there first. Starting it a second time would claim a
       server for it twice and send a second token, so the first one sent stops
       working while the server is still loading it. */
    [Fact]
    public async Task A_match_the_matchmaker_is_already_starting_is_left_to_it()
    {
        await fixture.ResetMatchmakingAsync();
        await fixture.ResetServersAsync();

        var match = await AddMatchAsync(MatchStatus.Pending);
        var server = await ReachableLookingServerAsync("srv");

        Assert.True(MatchmakerJanitor.Starting.TryAdd(match.Id, 0));
        try
        {
            await using var db = fixture.NewContext();
            Assert.Contains("being started", ConflictText(await StartAsync(db, server.Id, match.Id)));
        }
        finally
        {
            MatchmakerJanitor.Starting.TryRemove(match.Id, out _);
        }

        var after = await MatchAsync(match.Id);
        Assert.Null(after.ConfigTokenHash);
        Assert.Null(after.ServerId);
        await AssertUntouchedAsync(server);
    }

    /* Already on its map with players on the way: a new token would cut off
       the server that is about to report the result. */
    [Fact]
    public async Task A_match_whose_server_is_ready_is_not_started_again()
    {
        await fixture.ResetMatchmakingAsync();
        await fixture.ResetServersAsync();

        var match = await AddMatchAsync(MatchStatus.Pending, readyAt: DateTimeOffset.UtcNow, tokenHash: "issued");
        var server = await ReachableLookingServerAsync("srv");

        await using (var db = fixture.NewContext())
        {
            Assert.Contains("already been started", ConflictText(await StartAsync(db, server.Id, match.Id)));
        }

        var after = await MatchAsync(match.Id);
        Assert.Equal("issued", after.ConfigTokenHash);
        await AssertUntouchedAsync(server);
    }

    /* The way a start is allowed to happen: through the pool's locked claim, on
       the server the admin picked, then MatchStarter, then left exactly as the
       janitor leaves a failed start so its next pass can try again.

       The RCON password here cannot be read, so MatchStarter fails at once; what
       is being checked is the path, not CS2. The decoy was heard from more
       recently, so an unrestricted claim would have taken it instead. */
    [Fact]
    public async Task A_waiting_match_is_claimed_on_the_chosen_server_and_handed_to_MatchStarter()
    {
        await fixture.ResetMatchmakingAsync();
        await fixture.ResetServersAsync();

        var match = await AddMatchAsync(MatchStatus.Pending);
        var chosen = await fixture.AddServerAsync("chosen", lastSeen: DateTimeOffset.UtcNow.AddSeconds(-30));
        var decoy = await fixture.AddServerAsync("decoy");

        await using (var db = fixture.NewContext())
        {
            var answer = await StartAsync(db, chosen.Id, match.Id);
            Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsType<ObjectResult>(answer).StatusCode);
        }

        var after = await MatchAsync(match.Id);
        Assert.Equal(MatchStatus.Pending, after.Status);
        Assert.Equal(chosen.Id, after.ServerId);     // the claim recorded it
        Assert.Null(after.ConfigTokenHash);          // MatchStarter cleared its token
        Assert.Null(after.ServerReadyAt);
        await AssertUntouchedAsync(chosen);          // released again
        await AssertUntouchedAsync(decoy);
        Assert.False(MatchmakerJanitor.Starting.ContainsKey(match.Id));
    }

    /* The pool's rules apply to an admin too: a server it has not heard from
       is not handed out, by the matchmaker or by hand. */
    [Fact]
    public async Task A_server_the_pool_would_not_hand_out_is_refused()
    {
        await fixture.ResetMatchmakingAsync();
        await fixture.ResetServersAsync();

        var match = await AddMatchAsync(MatchStatus.Pending);
        var silent = await fixture.AddServerAsync("silent", lastSeen: DateTimeOffset.UtcNow.AddMinutes(-10));

        await using (var db = fixture.NewContext())
        {
            Assert.Contains("not free", ConflictText(await StartAsync(db, silent.Id, match.Id)));
        }

        var after = await MatchAsync(match.Id);
        Assert.Null(after.ConfigTokenHash);
        Assert.Null(after.ServerId);
        await AssertUntouchedAsync(silent);
    }
}
