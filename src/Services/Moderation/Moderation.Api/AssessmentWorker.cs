using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Moderation.Api;

public sealed class WorkerOptions
{
    /// <summary>Posts one instance assesses at the same time; it bounds concurrent provider calls.</summary>
    [Range(1, 64)]
    public int Concurrency { get; set; } = 2;
}

/// <summary>One loop claims as many due jobs as there are free slots; each job then runs on its own.</summary>
internal sealed class AssessmentWorker(
    IServiceScopeFactory scopes, AssessmentConfiguration configuration, IOptions<ModelOptions> options,
    IOptions<WorkerOptions> worker, IHostApplicationLifetime lifetime, ILogger<AssessmentWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(125);
    private readonly TimeSpan _lease = TimeSpan.FromSeconds(Math.Max(60, options.Value.TimeoutSeconds + 30));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var intake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        using var drain = new CancellationTokenSource();
        using var shutdown = intake.Token.Register(() => drain.CancelAfter(TimeSpan.FromSeconds(10)));
        var concurrency = worker.Value.Concurrency;
        using var slots = new SemaphoreSlim(concurrency, concurrency);
        try
        {
            while (true)
            {
                await slots.WaitAsync(intake.Token);
                var free = 1;
                while (slots.Wait(0)) free++;

                // Every claimed job starts at once, so no lease runs out in a local queue.
                List<AssessmentJob> jobs = [];
                try
                {
                    jobs = await ClaimAsync(free, intake.Token);
                }
                finally
                {
                    if (jobs.Count < free) slots.Release(free - jobs.Count);
                }
                foreach (var job in jobs)
                    _ = RunAsync(job, slots, drain.Token);
                if (jobs.Count == 0) await Task.Delay(IdlePoll, intake.Token);
            }
        }
        catch (OperationCanceledException) when (intake.IsCancellationRequested)
        {
        }

        // Jobs in progress keep their slots until they finish or the drain deadline cancels them.
        for (var i = 0; i < concurrency; i++) await slots.WaitAsync(CancellationToken.None);
    }

    private async Task<List<AssessmentJob>> ClaimAsync(int limit, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ModerationDbContext>()
                .ClaimAsync(configuration.Id, _lease, limit, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Assessment claim failed ({Kind})", ex.GetType().Name);
            return [];
        }
    }

    private async Task RunAsync(AssessmentJob job, SemaphoreSlim slots, CancellationToken drain)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AssessmentProcessor>().ProcessAsync(job, drain);
        }
        catch (Exception ex)
        {
            // Storage failures leave the lease reclaimable. Never log provider text.
            logger.LogWarning("Assessment worker failed ({Kind})", ex.GetType().Name);
        }
        finally
        {
            slots.Release();
        }
    }
}
