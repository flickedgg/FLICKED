using Flicked.Api.Controllers;
using Flicked.Api.Data;
using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flicked.Api.Tests;

/* What a player's history and profile stats count.

   A cancelled match is a row with a 0-0 score: a decline, an accept timeout or a
   stranded server. Counted, it shows as a draw nobody played and drags the win
   rate down for something the player never got to play. */
[Collection("pool")]
public class HistoryTests(PoolFixture fixture)
{
    // One player with a finished 13-5 win and a cancelled match; returns the player and a token for them.
    private async Task<(Player Player, string Token)> PlayerWithOneWinAndOneCancelAsync()
    {
        await using var db = fixture.NewContext();

        var player = new Player(0, $"test-{Guid.NewGuid():N}"[..12], 1000, 0, 0);
        db.Players.Add(player);
        await db.SaveChangesAsync();

        foreach (var (status, a, b) in new[] { (MatchStatus.Finished, 13, 5), (MatchStatus.Cancelled, 0, 0) })
        {
            var match = new Match { Map = "de_mirage", Status = status, ScoreA = a, ScoreB = b, PlayedAt = DateTimeOffset.UtcNow };
            match.Players.Add(new MatchPlayer { PlayerId = player.Id, Team = 0, Kills = 20, Deaths = 10, Adr = 90 });
            db.Matches.Add(match);
        }

        var token = Secrets.New();
        db.Sessions.Add(new Session
        {
            PlayerId = player.Id,
            TokenHash = Secrets.Hash(token),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
        });
        await db.SaveChangesAsync();
        return (player, token);
    }

    private static (HttpContext Http, CurrentPlayer Current) SignedIn(FlickedDbContext db, string token)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.Authorization = $"Bearer {token}";
        return (http, new CurrentPlayer(db, new HttpContextAccessor { HttpContext = http }));
    }

    [Fact]
    public async Task History_leaves_out_cancelled_matches()
    {
        var (_, token) = await PlayerWithOneWinAndOneCancelAsync();
        await using var db = fixture.NewContext();
        var (_, current) = SignedIn(db, token);

        var result = await new MatchesController(db, current).GetMatches(CancellationToken.None);

        var matches = Assert.IsAssignableFrom<IEnumerable<MatchSummary>>(Assert.IsType<OkObjectResult>(result).Value);
        var only = Assert.Single(matches);
        Assert.Equal("W", only.Result);
    }

    [Fact]
    public async Task Profile_stats_leave_out_cancelled_matches()
    {
        var (_, token) = await PlayerWithOneWinAndOneCancelAsync();
        await using var db = fixture.NewContext();
        var (http, current) = SignedIn(db, token);
        var config = new ConfigurationBuilder().Build();

        var controller = new AuthController(db,
            new SteamOpenId(new HttpClient(), NullLogger<SteamOpenId>.Instance),
            new SteamProfile(new HttpClient(), config, NullLogger<SteamProfile>.Instance),
            new Admins(config), current, config, NullLogger<AuthController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var me = Assert.IsType<AuthController.MeResponse>(Assert.IsType<OkObjectResult>(await controller.Me(CancellationToken.None)).Value);
        Assert.Equal(1, me.Stats.Matches);
        Assert.Equal(100, me.Stats.WinRate);
    }
}
