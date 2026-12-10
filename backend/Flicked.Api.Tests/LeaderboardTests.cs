using Flicked.Api.Controllers;
using Flicked.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace Flicked.Api.Tests;

/* The seeded demo players were sharing the board with real people on every
   instance that ran the migrations. A real account always has a Steam ID. */
[Collection("pool")]
public class LeaderboardTests(PoolFixture fixture)
{
    [Fact]
    public async Task Only_players_who_signed_in_with_Steam_are_ranked()
    {
        await using (var seed = fixture.NewContext())
        {
            // rated far above anyone else, so they would top the board if counted at all
            seed.Players.Add(new Player(0, "demo-no-steam", 99_000, 0, 0));
            seed.Players.Add(new Player(0, "real-account", 98_000, 0, 0)
            {
                SteamId = $"7656{Random.Shared.NextInt64(1_000_000_000_000, 9_999_999_999_999)}",
            });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.NewContext();
        var result = await new LeaderboardController(db).GetLeaderboard(CancellationToken.None);
        var board = Assert.IsAssignableFrom<IEnumerable<LeaderboardEntry>>(Assert.IsType<OkObjectResult>(result).Value).ToList();

        Assert.DoesNotContain(board, e => e.Name == "demo-no-steam");
        Assert.Equal("real-account", board[0].Name);
        Assert.Equal(1, board[0].Rank);
    }
}
