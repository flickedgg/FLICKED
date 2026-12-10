using Flicked.Api.Data;
using Flicked.Api.Models;
using Flicked.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Flicked.Api.Controllers;

/* Stepping in on a match, from the dashboard.

     POST   /api/admin/matches/{id}/cancel   end a match that has not ended

   Admins only, checked on every route like the other admin controllers. */
[ApiController]
[Route("api/admin/matches")]
public class AdminMatchesController(
    FlickedDbContext db,
    CurrentPlayer current,
    Matchmaker matchmaker,
    ILogger<AdminMatchesController> log) : ControllerBase
{
    /* Cancel a stuck or unwanted match without waiting out its deadline, which
       for a match nobody connected to is twenty minutes and for a live one is
       ninety. Through the matchmaker's own cancel (see
       Matchmaker.CancelByAdminAsync), so its server is released in the same
       transaction and a result or the janitor landing at the same moment
       either wins or loses cleanly. Nobody is requeued.

       A series_end that still arrives for a match cancelled while Live is
       counted, as it is after the janitor's cancel (MatchResults.FinishAsync):
       the game was played, and a real result beats either kind of guess. */
    [HttpPost("{id:int}/cancel")]
    public async Task<IActionResult> Cancel(int id, CancellationToken ct)
    {
        if (await Denied(ct) is { } denial) return denial;

        var status = await db.Matches
            .Where(m => m.Id == id)
            .Select(m => (MatchStatus?)m.Status)
            .FirstOrDefaultAsync(ct);

        if (status is null) return NotFound("No such match.");
        if (status == MatchStatus.Finished) return Conflict("That match is finished. Its result stands.");
        if (status == MatchStatus.Cancelled) return Conflict("That match is already cancelled.");

        switch (await matchmaker.CancelByAdminAsync(id, ct))
        {
            case Matchmaker.CancelOutcome.BeingStarted:
                return Conflict("That match is being started on a server right now. Try again in a moment.");
            case Matchmaker.CancelOutcome.MovedOn:
                return Conflict("That match has just ended. Reload to see how.");
        }

        var admin = (await current.GetAsync(ct))!;
        log.LogWarning("Match {MatchId} ({Status}) cancelled by admin {Admin} ({PlayerId})",
            id, status, Logs.OneLine(admin.Name), admin.Id);
        return NoContent();
    }

    private async Task<IActionResult?> Denied(CancellationToken ct)
    {
        var me = await current.GetAsync(ct);
        if (me is null) return Unauthorized();
        return me.IsAdmin ? null : StatusCode(StatusCodes.Status403Forbidden, "Admins only.");
    }
}
