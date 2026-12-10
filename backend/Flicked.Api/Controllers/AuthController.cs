using Flicked.Api.Data;
using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Flicked.Api.Controllers;

/*
     GET  /auth/steam/login?port=1421   the launcher opens this in the system browser
     GET  /auth/steam/callback          Steam sends the browser here when it is done
     POST /auth/exchange                the launcher itself, swapping a code for a token
     POST /auth/logout                  the launcher, ending a session
*/

[ApiController]
[Route("auth")]
public class AuthController(
    FlickedDbContext db,
    SteamOpenId steam,
    SteamProfile steamProfile,
    Admins admins,
    CurrentPlayer current,
    IConfiguration config,
    ILogger<AuthController> log) : ControllerBase
{
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);

    // one spelling each, because Steam's answer is checked against the URL we sent it to
    private const string LauncherCallback = "/auth/steam/callback";
    private const string WebCallbackPath = "/auth/web/callback";

    [HttpGet("steam/login")]
    public IActionResult Login([FromQuery] int port)
    {
        if (port is < 1024 or > 65535) return BadRequest("Bad port.");

        var callback = $"{PublicUrl()}{LauncherCallback}?port={port}";

        return Redirect(SteamOpenId.BuildLoginUrl(callback, PublicUrl()));
    }

    [HttpGet("steam/callback")]
    public async Task<IActionResult> Callback([FromQuery] int port, CancellationToken ct)
    {
        if (port is < 1024 or > 65535) return BadRequest("Bad port.");

        var steamId = await steam.VerifyAsync(Request.Query, PublicUrl() + LauncherCallback, ct);
        if (steamId is null) return Unauthorized("Steam could not confirm that sign-in.");

        var player = await FindOrCreatePlayerAsync(steamId, ct);

        var code = Secrets.New();
        db.LoginCodes.Add(new LoginCode
        {
            Id = Guid.NewGuid(),
            PlayerId = player.Id,
            CodeHash = Secrets.Hash(code),
            ExpiresAt = DateTimeOffset.UtcNow + CodeLifetime,
        });
        await db.SaveChangesAsync(ct);

        log.LogInformation("Steam sign-in for player {PlayerId}", player.Id);

        return Redirect($"http://127.0.0.1:{port}/callback?code={code}");
    }

    /* The dashboard's sign-in.

       Same Steam verification as the launcher's; only the ending differs. A
       browser cannot hold a token the way the launcher does, so the session goes
       into an HttpOnly cookie: sent automatically, unreadable from JavaScript, so
       a scripting bug on the dashboard cannot walk off with an admin session. */
    [HttpGet("web/login")]
    public IActionResult WebLogin([FromQuery] string? returnTo)
    {
        var callback = $"{PublicUrl()}{WebCallbackPath}?returnTo={Uri.EscapeDataString(SafePath(returnTo))}";
        return Redirect(SteamOpenId.BuildLoginUrl(callback, PublicUrl()));
    }

    [HttpGet("web/callback")]
    public async Task<IActionResult> WebCallback([FromQuery] string? returnTo, CancellationToken ct)
    {
        var steamId = await steam.VerifyAsync(Request.Query, PublicUrl() + WebCallbackPath, ct);
        if (steamId is null) return Unauthorized("Steam could not confirm that sign-in.");

        var player = await FindOrCreatePlayerAsync(steamId, ct);

        var token = Secrets.New();
        var now = DateTimeOffset.UtcNow;
        db.Sessions.Add(new Session
        {
            Id = Guid.NewGuid(),
            PlayerId = player.Id,
            TokenHash = Secrets.Hash(token),
            CreatedAt = now,
            ExpiresAt = now + SessionLifetime,
        });
        await db.SaveChangesAsync(ct);

        Response.Cookies.Append(SessionCookie, token, new CookieOptions
        {
            HttpOnly = true,                 // scripts cannot read it
            Secure = Request.IsHttps,        // https only, once there is https
            SameSite = SameSiteMode.Lax,     // not sent from other sites' requests
            Path = "/",
            Expires = now + SessionLifetime,
        });

        log.LogInformation("Dashboard sign-in for player {PlayerId}", player.Id);
        return Redirect($"{DashboardUrl()}{SafePath(returnTo)}");
    }

    public record ExchangeRequest(string Code);
    public record SessionResponse(string Token, DateTimeOffset ExpiresAt, int PlayerId, string Name, string? SteamId, string? AvatarUrl);

    [HttpPost("exchange")]
    public async Task<IActionResult> Exchange([FromBody] ExchangeRequest body, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var hash = Secrets.Hash(body.Code);

        /* The claim, as one conditional UPDATE (like MatchResults.FinishAsync).
           Reading the code and then marking it used let two exchanges at once
           both read it unused and both get a session. */
        var claimed = await db.LoginCodes
            .Where(c => c.CodeHash == hash && c.UsedAt == null && c.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), ct);

        if (claimed != 1) return Unauthorized("That sign-in link is no longer valid.");

        var code = await db.LoginCodes
            .Include(c => c.Player)
            .SingleAsync(c => c.CodeHash == hash, ct);

        var token = Secrets.New();
        var session = new Session
        {
            Id = Guid.NewGuid(),
            PlayerId = code.PlayerId,
            TokenHash = Secrets.Hash(token),
            CreatedAt = now,
            ExpiresAt = now + SessionLifetime,
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(ct);

        return Ok(new SessionResponse(token, session.ExpiresAt, code.PlayerId,
                                      code.Player!.Name, code.Player.SteamId, code.Player.AvatarUrl));
    }

    public record PlayerStats(int Matches, int WinRate, double Kd, int Adr);
    public record MeResponse(int Id, string Name, string? SteamId, string? AvatarUrl,
                             int Rating, string Division, bool IsAdmin, PlayerStats Stats);

    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var player = await current.GetAsync(ct);
        if (player is null) return Unauthorized();

        /* Stats are counted from the match rows rather than stored on the player.
           A stored "kd" column would be another number that can drift from the
           matches it claims to summarise. Only the columns needed are fetched. */
        var rows = await db.MatchPlayers
            // only finished matches: a cancelled one is a 0-0 that would count as played and not won
            .Where(mp => mp.PlayerId == player.Id && mp.Match!.Status == MatchStatus.Finished)
            .Select(mp => new
            {
                mp.Kills,
                mp.Deaths,
                mp.Adr,
                Won = mp.Team == 0 ? mp.Match!.ScoreA > mp.Match.ScoreB
                                   : mp.Match!.ScoreB > mp.Match.ScoreA,
            })
            .AsNoTracking()
            .ToListAsync(ct);

        var stats = new PlayerStats(
            Matches: rows.Count,
            // nobody has played yet: zeros, not a division by zero
            WinRate: rows.Count == 0 ? 0 : (int)Math.Round(rows.Count(r => r.Won) * 100.0 / rows.Count),
            // deaths can be 0 in a single match, so divide by at least one
            Kd: rows.Count == 0 ? 0 : Math.Round(rows.Sum(r => r.Kills) / (double)Math.Max(1, rows.Sum(r => r.Deaths)), 2),
            Adr: rows.Count == 0 ? 0 : (int)Math.Round(rows.Average(r => r.Adr)));

        return Ok(new MeResponse(player.Id, player.Name, player.SteamId, player.AvatarUrl,
                                 player.Rating, Divisions.For(player.Rating), player.IsAdmin, stats));
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        // the launcher sends a header, the dashboard a cookie
        var header = Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : Request.Cookies[SessionCookie];

        Response.Cookies.Delete(SessionCookie, new CookieOptions { Path = "/" });
        if (string.IsNullOrEmpty(token)) return NoContent();

        var hash = Secrets.Hash(token);
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.TokenHash == hash, ct);
        if (session is not null && session.RevokedAt is null)
        {
            session.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        return NoContent();
    }

    private async Task<Player> FindOrCreatePlayerAsync(string steamId, CancellationToken ct)
    {
        var profile = await steamProfile.FetchAsync(steamId, ct);
        var existing = await db.Players.FirstOrDefaultAsync(p => p.SteamId == steamId, ct);

        if (existing is not null)
        {
            if (profile is not null)
            {
                existing.Name = profile.PersonaName;
                existing.AvatarUrl = profile.AvatarUrl;
            }
            // configuration grants admin, never revokes it
            if (!existing.IsAdmin && admins.Includes(steamId)) existing.IsAdmin = true;
            await db.SaveChangesAsync(ct);
            return existing;
        }

        var created = new Player(
            id: 0,                                          
            name: profile?.PersonaName ?? $"Player {steamId[^4..]}",
            rating: Rating.Start,
            wins: 0,
            losses: 0,
            steamId: steamId,
            avatarUrl: profile?.AvatarUrl)
        {
            IsAdmin = admins.Includes(steamId),
        };

        db.Players.Add(created);
        await db.SaveChangesAsync(ct);
        return created;
    }

    public const string SessionCookie = "flicked.session";

    /* Only a path on our own dashboard is ever redirected to.

       Without this check, /auth/web/login?returnTo=https://evil.example would make
       the backend bounce a freshly signed-in admin to somebody else's site: an open
       redirect, and a convincing way to phish people with a link that really is yours.

       IsLocalUrl is what decides, rather than a version of it written here. The
       shapes that have to be refused are more interesting than they look - an
       absolute URL, a protocol-relative "//host", and "/\host", which a browser
       folds into the second while picking a URL apart - and ASP.NET Core already
       answers exactly this question, on a path everyone else's sign-in flow uses
       too. A guard this small is still a guard, and the framework's is the one
       that gets corrected when somebody finds the next shape.

       The leading slash is ours to insist on: IsLocalUrl also accepts "~/page",
       which is a path to MVC and nonsense once an origin is concatenated in front
       of it.

       And that origin is the other half of this. With DashboardUrl() in front,
       the URL's authority is settled before any of this is read, so the worst a
       returnTo can reach is a different page of the dashboard. Keep the origin,
       or a guard on the shape of a path stops being enough. */
    private string SafePath(string? returnTo) =>
        !string.IsNullOrWhiteSpace(returnTo)
        && Url.IsLocalUrl(returnTo)
        && returnTo[0] == '/'
            ? returnTo
            : "/";

    private string DashboardUrl() =>
        (config["Dashboard:Url"] ?? config["FLICKED_DASHBOARD_URL"] ?? "http://localhost:3000").TrimEnd('/');

    private string PublicUrl() =>
        config["Steam:PublicUrl"]?.TrimEnd('/')
        ?? throw new InvalidOperationException("Steam:PublicUrl is not configured.");
}
