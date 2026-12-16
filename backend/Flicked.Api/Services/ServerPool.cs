using Flicked.Api.Data;
using Flicked.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Flicked.Api.Services;

/* Handing servers out, and taking them back.

   This is the heart of the pool, and the only place in FLICKED where two things
   can genuinely happen at the same instant: two matches filling up together and
   both reaching for the last free server. */
public class ServerPool(FlickedDbContext db, Rcon rcon, ServerSecrets secrets, ILogger<ServerPool> log)
{
    /// No heartbeat for this long and a server stops being handed out.
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(90);

    /* A claimed server waiting for players. Long enough for a map to load, ten
       people to connect and everyone to ready up, which five minutes was not. If
       the match never starts, the pool waits this long before taking it back. */
    public static readonly TimeSpan ReserveLease = TimeSpan.FromMinutes(20);

    /// A match in progress. Longer than any real CS2 match, so this only fires
    /// when something has gone wrong and nobody reported the result.
    public static readonly TimeSpan MatchLease = TimeSpan.FromMinutes(90);

    /* Takes a free server for a match, or returns null when there is none.

       The interesting line is FOR UPDATE SKIP LOCKED. Without it, two requests
       can read the same idle row, both decide it is free, and both claim it: ten
       players land on a server already running somebody else's match. A plain
       transaction does not help, because reading does not block reading.

       FOR UPDATE locks the row this transaction picked. SKIP LOCKED tells any
       other transaction to ignore locked rows and take the next free one instead
       of queueing behind us. The result is that concurrent claims hand out
       different servers, and nobody waits.

       `serverId` narrows the free server to that one, for an admin starting a
       match on a server they picked. Same lock, same rules: a server the pool
       would not hand to the matchmaker is not handed to an admin either. */
    public async Task<GameServer?> ClaimAsync(ServerType type, int matchId, int? serverId = null,
                                              CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var alive = now - Silence;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        /* A server this match already holds comes back to it.

           Starting a match takes as long as a map change, and anything that
           interrupts it partway (a restart, a failed config fetch) leaves the
           server reserved with the match still Pending. Without this, the retry
           asks for a free server, finds its own sitting there marked Reserved,
           and waits for a lease that has twenty minutes to run: the match
           deadlocks against itself. */
        var held = await db.Servers
            .FromSql($"""
                SELECT * FROM "Servers"
                WHERE "CurrentMatchId" = {matchId}
                  AND "Status" = 'Reserved'
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """)
            .FirstOrDefaultAsync(ct);

        if (held is not null)
        {
            held.LeaseUntil = now + ReserveLease;
            await NoteServerAsync(matchId, held.Id, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            log.LogInformation("Server {Name} still held for match {MatchId}; reusing it", held.Name, matchId);
            return held;
        }

        // Raw SQL because EF has no way to express FOR UPDATE SKIP LOCKED.
        // Status and Type are stored as text (see FlickedDbContext).
        var server = await db.Servers
            .FromSql($"""
                SELECT * FROM "Servers"
                WHERE "IsEnabled"
                  AND "Status" = 'Idle'
                  AND "Type" = {type.ToString()}
                  AND "LastSeenAt" > {alive}
                  AND ({serverId}::integer IS NULL OR "Id" = {serverId})
                ORDER BY "LastSeenAt" DESC
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """)
            .FirstOrDefaultAsync(ct);

        if (server is null)
        {
            await tx.RollbackAsync(ct);
            log.LogWarning("No free {Type} server for match {MatchId}", type, matchId);
            return null;
        }

        server.Status = ServerStatus.Reserved;
        server.CurrentMatchId = matchId;
        server.LeaseUntil = now + ReserveLease;
        await NoteServerAsync(matchId, server.Id, ct);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        log.LogInformation("Server {Name} claimed for match {MatchId}", server.Name, matchId);
        return server;
    }

    /* Record on the match which server it went to, in the same transaction as
       the claim.

       The match's own copy, because the server's is cleared on release and this
       is what later says a result came from the server the match was sent to (see
       Match.ServerId). Saving it with the claim means there is no instant where a
       server is holding a match that does not know it. */
    private async Task NoteServerAsync(int matchId, int serverId, CancellationToken ct)
    {
        var match = await db.Matches.FirstOrDefaultAsync(m => m.Id == matchId, ct);
        if (match is not null) match.ServerId = serverId;
    }

    /// The players have connected: the lease becomes a match-length one.
    public async Task MarkHostingAsync(int serverId, CancellationToken ct = default)
    {
        var server = await db.Servers.FirstOrDefaultAsync(s => s.Id == serverId, ct);
        if (server is null || server.Status != ServerStatus.Reserved) return;

        server.Status = ServerStatus.Hosting;
        server.LeaseUntil = DateTimeOffset.UtcNow + MatchLease;
        await db.SaveChangesAsync(ct);
    }

    /* Back into the pool, if it is still holding `matchId`. Safe to call twice:
       releasing a free server does nothing.

       By match as well as by server, because the caller's view can be old. A lease
       that ran out was swept and the server may since have been claimed for
       another match; freeing it by id alone would hand that match's server out a
       second time. Matchmaker.CancelAsync releases by match for the same reason. */
    public async Task ReleaseAsync(int serverId, int matchId, CancellationToken ct = default)
    {
        var released = await db.Servers
            .Where(s => s.Id == serverId && s.CurrentMatchId == matchId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, ServerStatus.Idle)
                .SetProperty(x => x.CurrentMatchId, (int?)null)
                .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null), ct);

        if (released == 1) log.LogInformation("Server {ServerId} released from match {MatchId}", serverId, matchId);
    }

    /* The safety net, run on a timer.

       Two failures it cleans up:

         a claim nobody ever used, or a match that never reported finishing: the
         lease runs out and the server goes back into the pool, because otherwise
         one crash quietly removes a server from the network forever;

         a server that has stopped talking to us: marked offline so it is not
         handed out. It comes back by itself on the next heartbeat.

       Returns what it changed, which is what the tests assert on. */
    /* Is each server actually there?

       MatchZy does not call us, so nothing would ever move a server out of
       Offline on its own. Rather than require a custom plugin, the backend asks:
       an RCON round trip proves the machine is up, the password still works and
       the port is open, which is exactly the channel a match needs. A server that
       answers becomes Idle; one that does not becomes Offline.

       Servers in a match are left alone: their lease decides, and a slow reply
       should not interrupt ten people playing. */
    public async Task<int> CheckAsync(CancellationToken ct = default)
    {
        var servers = await db.Servers
            .Where(s => s.IsEnabled && (s.Status == ServerStatus.Idle || s.Status == ServerStatus.Offline))
            .ToListAsync(ct);

        var changed = 0;
        foreach (var server in servers)
        {
            var password = secrets.TryDecrypt(server.RconPasswordEncrypted);
            if (password is null) continue;   // nothing to check with; admin must set it again

            // "echo" is the cheapest command that proves the whole path works
            var alive = await rcon.RunAsync(server.Host, server.Port, password, "echo flicked_ping", ct) is not null;
            var status = alive ? ServerStatus.Idle : ServerStatus.Offline;
            var now = DateTimeOffset.UtcNow;

            /* Only if it is still what was pinged. A ping can take half a minute,
               and a match may have claimed the server meanwhile; writing back what
               was read before would turn its claim Offline, or Idle and claimable
               a second time. The database decides, as it does for a match's status. */
            var written = await db.Servers
                .Where(s => s.Id == server.Id && s.Status == server.Status)
                .ExecuteUpdateAsync(s =>
                {
                    s.SetProperty(x => x.Status, status);
                    if (alive) s.SetProperty(x => x.LastSeenAt, now);
                }, ct);

            if (written == 1 && server.Status != status)
            {
                log.LogInformation("Server {Name} is now {Status}", server.Name, status);
                changed++;
            }
        }

        return changed;
    }

    public async Task<(int reclaimed, int offline)> SweepAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;

        var expired = await db.Servers
            .Where(s => s.LeaseUntil != null && s.LeaseUntil < now)
            .ToListAsync(ct);

        /* Each write repeats the condition that found the row. A lease runs out at
           the same deadline the matchmaker gives up on a match, so going_live, a
           cancel or a fresh claim can land between the read and the write; one
           that renewed or released the lease must not be undone by a stale view. */
        var reclaimed = 0;
        foreach (var server in expired)
        {
            if (await db.Servers
                    .Where(s => s.Id == server.Id && s.LeaseUntil != null && s.LeaseUntil < now)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, ServerStatus.Idle)
                        .SetProperty(x => x.CurrentMatchId, (int?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null), ct) == 0) continue;

            log.LogWarning("Lease expired on {Name} (match {MatchId}); returning it to the pool",
                server.Name, server.CurrentMatchId);
            reclaimed++;
        }

        // Quiet servers stop being handed out. Anything mid-match is left alone:
        // its lease is the thing that decides, not its silence.
        var offline = await db.Servers
            .Where(s => s.Status == ServerStatus.Idle
                     && (s.LastSeenAt == null || s.LastSeenAt < now - Silence))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ServerStatus.Offline), ct);

        return (reclaimed, offline);
    }
}
