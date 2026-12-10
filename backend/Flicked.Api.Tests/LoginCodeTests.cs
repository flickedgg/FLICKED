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

/* The launcher's one-time code, swapped for a session token.

   "One-time" is the whole promise (docs/ARCHITECTURE.md §3), and the case that
   breaks it is two exchanges of one code at the same instant: both would read it
   unused before either marked it used. Against a real database, like the other
   races in this suite, because that is the only place the race exists. */
[Collection("pool")]
public class LoginCodeTests(PoolFixture fixture)
{
    // Exchange touches nothing but the database, so the rest is inert
    private static AuthController NewController(FlickedDbContext db)
    {
        var config = new ConfigurationBuilder().Build();
        return new AuthController(
            db,
            new SteamOpenId(new HttpClient(), NullLogger<SteamOpenId>.Instance),
            new SteamProfile(new HttpClient(), config, NullLogger<SteamProfile>.Instance),
            new Admins(config),
            new CurrentPlayer(db, new HttpContextAccessor { HttpContext = new DefaultHttpContext() }),
            config,
            NullLogger<AuthController>.Instance);
    }

    private async Task<string> AddCodeAsync(DateTimeOffset expiresAt)
    {
        var player = (await fixture.AddPlayersAsync(1, 1000)).Single();
        var code = Secrets.New();

        await using var db = fixture.NewContext();
        db.LoginCodes.Add(new LoginCode
        {
            Id = Guid.NewGuid(),
            PlayerId = player.Id,
            CodeHash = Secrets.Hash(code),
            ExpiresAt = expiresAt,
        });
        await db.SaveChangesAsync();
        return code;
    }

    private async Task<IActionResult> ExchangeAsync(string code)
    {
        await using var db = fixture.NewContext();
        return await NewController(db).Exchange(new AuthController.ExchangeRequest(code), CancellationToken.None);
    }

    [Fact]
    public async Task A_code_is_exchanged_once_and_then_refused()
    {
        await fixture.ResetMatchmakingAsync();
        var code = await AddCodeAsync(DateTimeOffset.UtcNow.AddMinutes(2));

        Assert.IsType<OkObjectResult>(await ExchangeAsync(code));
        Assert.IsType<UnauthorizedObjectResult>(await ExchangeAsync(code));
    }

    [Fact]
    public async Task An_expired_code_is_refused()
    {
        await fixture.ResetMatchmakingAsync();
        var code = await AddCodeAsync(DateTimeOffset.UtcNow.AddSeconds(-1));

        Assert.IsType<UnauthorizedObjectResult>(await ExchangeAsync(code));
    }

    /* The race. Several at once rather than two, each on its own connection.

       The connections are opened, and the query run once, before the code
       exists. Otherwise opening a connection costs far more than an exchange,
       the first one finishes before the rest have started, and a
       check-then-write passes a test it should fail. */
    [Fact]
    public async Task The_same_code_exchanged_at_once_yields_one_session()
    {
        await fixture.ResetMatchmakingAsync();

        var contexts = Enumerable.Range(0, 8).Select(_ => fixture.NewContext()).ToList();
        foreach (var db in contexts)
        {
            await db.Database.OpenConnectionAsync();
            await NewController(db).Exchange(new AuthController.ExchangeRequest("warm-up"), CancellationToken.None);
        }

        var code = await AddCodeAsync(DateTimeOffset.UtcNow.AddMinutes(2));

        var answers = await Task.WhenAll(contexts.Select(db =>
            NewController(db).Exchange(new AuthController.ExchangeRequest(code), CancellationToken.None)));
        foreach (var db in contexts) await db.DisposeAsync();

        Assert.Single(answers.OfType<OkObjectResult>());
        Assert.Equal(7, answers.OfType<UnauthorizedObjectResult>().Count());

        await using var check = fixture.NewContext();
        var playerId = await check.LoginCodes.Where(c => c.CodeHash == Secrets.Hash(code))
                                          .Select(c => c.PlayerId).SingleAsync();
        Assert.Equal(1, await check.Sessions.CountAsync(s => s.PlayerId == playerId));
    }
}
