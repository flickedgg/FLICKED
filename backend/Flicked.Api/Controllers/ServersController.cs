using Flicked.Api.Data;
using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Flicked.Api.Controllers;

/* What a CS2 server calls, authenticated with its own token (X-Server-Token).

     POST /api/servers/heartbeat   "still here", every 30 seconds or so

   Nothing here accepts a player session: a person should never be able to speak
   as a server, and a server has no business reading a player's data. */
[ApiController]
[Route("api/servers")]
public class ServersController(
    FlickedDbContext db,
    ServerAuth auth,
    ILogger<ServersController> log) : ControllerBase
{
    public record HeartbeatResponse(string Status, int? MatchId);

    [HttpPost("heartbeat")]
    public async Task<IActionResult> Heartbeat(CancellationToken ct)
    {
        var server = await auth.GetAsync(ct);
        if (server is null) return Unauthorized();

        var now = DateTimeOffset.UtcNow;

        /* A server that was written off comes back by itself. Only Offline is
           changed: a Reserved or Hosting server is mid-match, and a heartbeat is
           not the thing that ends a match.

           Only if it is still Offline when written, not when read above: the
           health check can bring it back and a match claim it in between, and
           "Idle" landing on that claim would hand the server out twice. */
        var cameBack = await db.Servers
            .Where(s => s.Id == server.Id && s.Status == ServerStatus.Offline && s.IsEnabled)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, ServerStatus.Idle)
                .SetProperty(x => x.LastSeenAt, now), ct) == 1;

        if (!cameBack)
        {
            await db.Servers.Where(s => s.Id == server.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAt, now), ct);
        }

        // the row as written, not as first read, so the reply below is the truth
        await db.Entry(server).ReloadAsync(ct);

        if (cameBack) log.LogInformation("Server {Name} is back", server.Name);

        /* The reply tells the server what we think it is doing. A server that
           restarted mid-match learns there is a match it should be running, and
           one holding a stale match id learns to forget it. */
        return Ok(new HeartbeatResponse(server.Status.ToString(), server.CurrentMatchId));
    }
}
