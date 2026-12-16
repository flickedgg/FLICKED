using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Flicked.Api.Tests;

/* What the sign-in sweep deletes, and above all what it must not.

   Deleting a session that still works signs somebody out mid-match; deleting a
   code that is still valid breaks a sign-in in progress. So every row that can
   still authenticate is checked to survive, next to the ones that cannot. */
[Collection("pool")]
public class SignInSweepTests(PoolFixture fixture)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly DateTimeOffset PastGrace = Now - SignInSweep.Grace - TimeSpan.FromHours(1);
    private static readonly DateTimeOffset InsideGrace = Now - SignInSweep.Grace + TimeSpan.FromHours(1);

    [Fact]
    public async Task Deletes_only_sessions_nobody_can_use_past_the_grace()
    {
        await fixture.ResetMatchmakingAsync();
        var player = (await fixture.AddPlayersAsync(1, 1000)).Single();

        var active = await AddSessionAsync(player, expiresAt: Now.AddDays(30));
        // revoked long ago, but would not have expired yet: revoked is enough
        var revoked = await AddSessionAsync(player, expiresAt: Now.AddDays(30), revokedAt: PastGrace);
        var expired = await AddSessionAsync(player, expiresAt: PastGrace);
        var justRevoked = await AddSessionAsync(player, expiresAt: Now.AddDays(30), revokedAt: InsideGrace);
        var justExpired = await AddSessionAsync(player, expiresAt: InsideGrace);

        await using (var db = fixture.NewContext()) await SignInSweep.RunAsync(db);

        await using var check = fixture.NewContext();
        var left = await check.Sessions.Where(s => s.PlayerId == player.Id).Select(s => s.Id).ToListAsync();
        Assert.Equal(new[] { active, justRevoked, justExpired }.Order(), left.Order());
    }

    [Fact]
    public async Task Deletes_only_codes_nobody_can_use_past_the_grace()
    {
        await fixture.ResetMatchmakingAsync();
        var player = (await fixture.AddPlayersAsync(1, 1000)).Single();

        var unused = await AddCodeAsync(player, expiresAt: Now.AddMinutes(2));
        var used = await AddCodeAsync(player, expiresAt: Now.AddMinutes(2), usedAt: PastGrace);
        var expired = await AddCodeAsync(player, expiresAt: PastGrace);
        var justUsed = await AddCodeAsync(player, expiresAt: Now.AddMinutes(2), usedAt: InsideGrace);
        var justExpired = await AddCodeAsync(player, expiresAt: InsideGrace);

        await using (var db = fixture.NewContext()) await SignInSweep.RunAsync(db);

        await using var check = fixture.NewContext();
        var left = await check.LoginCodes.Where(c => c.PlayerId == player.Id).Select(c => c.Id).ToListAsync();
        Assert.Equal(new[] { unused, justUsed, justExpired }.Order(), left.Order());
    }

    private async Task<Guid> AddSessionAsync(Player player, DateTimeOffset expiresAt, DateTimeOffset? revokedAt = null)
    {
        await using var db = fixture.NewContext();
        var session = new Session
        {
            Id = Guid.NewGuid(),
            PlayerId = player.Id,
            TokenHash = Secrets.Hash(Secrets.New()),
            CreatedAt = Now - TimeSpan.FromDays(40),
            ExpiresAt = expiresAt,
            RevokedAt = revokedAt,
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        return session.Id;
    }

    private async Task<Guid> AddCodeAsync(Player player, DateTimeOffset expiresAt, DateTimeOffset? usedAt = null)
    {
        await using var db = fixture.NewContext();
        var code = new LoginCode
        {
            Id = Guid.NewGuid(),
            PlayerId = player.Id,
            CodeHash = Secrets.Hash(Secrets.New()),
            ExpiresAt = expiresAt,
            UsedAt = usedAt,
        };
        db.LoginCodes.Add(code);
        await db.SaveChangesAsync();
        return code.Id;
    }
}
