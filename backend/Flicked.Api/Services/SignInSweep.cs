using Flicked.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Flicked.Api.Services;

/* Deleting sign-ins that can never be used again.

   Every launch of the launcher and every dashboard visit can leave a Session, and
   every Steam sign-in a LoginCode, and nothing ever removed either. Only rows
   that no longer authenticate anybody go: a session that was revoked or has
   expired (CurrentPlayer refuses both, see Session.IsActive), a code that was
   used or has expired (AuthController.Exchange refuses both). A live session has
   no RevokedAt and an ExpiresAt in the future, so it can match neither condition.

   Each condition is a day in the past rather than now, so a sign-in that just
   failed or just ended is still there to look at when somebody asks why. */
public static class SignInSweep
{
    public static readonly TimeSpan Grace = TimeSpan.FromDays(1);

    public static async Task<(int Sessions, int Codes)> RunAsync(FlickedDbContext db, CancellationToken ct = default)
    {
        var before = DateTimeOffset.UtcNow - Grace;

        var sessions = await db.Sessions
            .Where(s => s.RevokedAt < before || s.ExpiresAt < before)
            .ExecuteDeleteAsync(ct);

        var codes = await db.LoginCodes
            .Where(c => c.UsedAt < before || c.ExpiresAt < before)
            .ExecuteDeleteAsync(ct);

        return (sessions, codes);
    }
}
