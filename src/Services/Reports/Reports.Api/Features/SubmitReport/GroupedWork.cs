using BuildingBlocks.Messaging;

namespace Reports.Api;

/// <summary>
/// Runs concurrent requests together. There is no timer: requests that arrive while every worker is busy form the
/// next group, so a lone request runs at once and groups grow only with load.
/// </summary>
internal sealed class GroupedWork<TInput, TResult>(int workers, int maxGroup, Func<TInput[], Task<TResult[]>> run)
{
    private sealed record Item(TInput Input, CancellationToken Abandoned)
    {
        public TaskCompletionSource<TResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Queue<Item> _waiting = new();
    private int _running;

    /// <summary>Cancelling stops the wait. Work whose group has already started can still commit.</summary>
    public Task<TResult> RunAsync(TInput input, CancellationToken ct)
    {
        var item = new Item(input, ct);
        lock (_waiting)
        {
            _waiting.Enqueue(item);
            if (_running < workers)
            {
                _running++;
                // A worker serves many requests, so it must not inherit the trace of the one that started it.
                using (ExecutionContext.SuppressFlow()) _ = Task.Run(DrainAsync);
            }
        }
        return item.Result.Task.WaitAsync(ct);
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            var group = new List<Item>();
            lock (_waiting)
            {
                while (group.Count < maxGroup && _waiting.TryDequeue(out var item))
                    if (item.Abandoned.IsCancellationRequested) item.Result.TrySetCanceled(item.Abandoned);
                    else group.Add(item);
                if (group.Count == 0)
                {
                    _running--;
                    return;
                }
            }
            await RunGroupAsync(group);
        }
    }

    private async Task RunGroupAsync(List<Item> group)
    {
        try
        {
            var results = await run([.. group.Select(i => i.Input)]);
            for (var i = 0; i < group.Count; i++) group[i].Result.TrySetResult(results[i]);
        }
        catch (Exception ex) when (group.Count > 1 && MessageFailures.Classify(ex) is not TransientFailure)
        {
            // One request PostgreSQL refuses must not fail the others, so each runs alone.
            foreach (var item in group) await RunGroupAsync([item]);
        }
        catch (Exception ex)
        {
            foreach (var item in group)
            {
                item.Result.TrySetException(ex);
                _ = item.Result.Task.Exception; // Observed even when the caller has stopped waiting.
            }
        }
    }
}
