using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Asyncs.Semaphores;

namespace Soenneker.Flywheel.Postgres;

/// <summary>Records live queue and worker counts independently of dashboard connections.</summary>
public sealed class PostgresLiveActivityRecorder(PostgresJobStore store, ILogger<PostgresLiveActivityRecorder> logger) : BackgroundService
{
    private int _idle;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var changed = new AsyncSemaphore(0, 1);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        using var watchStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task watcher = Watch(changed, watchStop.Token);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // Arm before reading so a notification racing an empty sample cannot be lost.
                Volatile.Write(ref _idle, 1);
                bool active = false;
                try { active = await store.SampleLiveActivity(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception exception) { logger.LogWarning(exception, "Could not record Flywheel live activity."); }
                if (active) Volatile.Write(ref _idle, 0);
                // Keep active samples on a fixed cadence; waiting a full second after
                // each store call accumulates its latency and skips history buckets.
                if (active) await timer.WaitForNextTickAsync(stoppingToken);
                else
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    // A notification consumes one permit permanently.
                    try { _ = await changed.Acquire(timeout.Token); }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await watchStop.CancelAsync();
            await watcher;
        }
    }

    private async Task Watch(AsyncSemaphore changed, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await foreach (JobChange change in store.Watch(token))
                    if (change.Kind is "Job" or "Resync" && Interlocked.Exchange(ref _idle, 0) != 0 && changed.CurrentCount == 0)
                        changed.Release();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception exception) { logger.LogWarning(exception, "Could not subscribe to Flywheel live activity."); }
            try { await Task.Delay(TimeSpan.FromSeconds(2), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        }
    }
}

