using Flicked.Api.Data;

namespace Flicked.Api.Services;

/* Runs ServerPool.SweepAsync on a timer: expired leases back into the pool,
   silent servers marked offline. And, far less often, SignInSweep.

   A BackgroundService is a singleton and lives as long as the app, while a
   DbContext is scoped to a request and must not be shared or kept. So each pass
   opens its own scope, exactly as a request would. Holding one context here for
   the life of the process is the standard way to leak memory and see stale data
   in a .NET app. */
public class PoolJanitor(IServiceScopeFactory scopes, ILogger<PoolJanitor> log) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    /* Dead sign-ins pile up over days, not seconds, so once an hour is plenty;
       the first pass after a start runs it. */
    private static readonly TimeSpan SignInsEvery = TimeSpan.FromHours(1);
    private DateTimeOffset _signInsSwept = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(Every);

        while (!stopping.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var pool = scope.ServiceProvider.GetRequiredService<ServerPool>();
                await pool.SweepAsync(stopping);
                // and ask each free server whether it is still there
                await pool.CheckAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;   // shutting down, not a failure
            }
            catch (Exception e)
            {
                /* Swallowed on purpose. An unhandled exception here would end the
                   loop for the life of the process, and the pool would silently
                   stop being tidied. The database being briefly unreachable
                   should cost one pass, not all of them. */
                log.LogError(e, "Pool sweep failed; carrying on");
            }

            // Its own try, so a failure here never costs the pool its sweep, or the reverse.
            if (DateTimeOffset.UtcNow - _signInsSwept >= SignInsEvery)
            {
                // stamped first: a failing sweep is retried in an hour, not every 30s
                _signInsSwept = DateTimeOffset.UtcNow;
                try
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<FlickedDbContext>();
                    var (sessions, codes) = await SignInSweep.RunAsync(db, stopping);
                    if (sessions + codes > 0)
                        log.LogInformation("Deleted {Sessions} dead sessions and {Codes} dead login codes", sessions, codes);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    log.LogError(e, "Sign-in sweep failed; carrying on");
                }
            }

            try { await timer.WaitForNextTickAsync(stopping); }
            catch (OperationCanceledException) { break; }
        }
    }
}
