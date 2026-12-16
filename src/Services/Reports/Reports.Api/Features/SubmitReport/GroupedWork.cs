using System.Diagnostics;
using System.Diagnostics.Metrics;
using BuildingBlocks.Messaging;

namespace Reports.Api;

internal sealed class SubmissionUnavailableException : Exception;

internal static class SubmissionMetrics
{
    internal static readonly UpDownCounter<long> Depth = ForumTelemetry.Meter.CreateUpDownCounter<long>("reports.queue.depth");
    internal static readonly Counter<long> Rejected = ForumTelemetry.Meter.CreateCounter<long>("reports.queue.rejected");
    internal static readonly Histogram<double> Wait = ForumTelemetry.Meter.CreateHistogram<double>("reports.queue.wait", "s");
    internal static readonly Histogram<int> Size = ForumTelemetry.Meter.CreateHistogram<int>("reports.batch.size");
    internal static readonly Histogram<double> Duration = ForumTelemetry.Meter.CreateHistogram<double>("reports.batch.duration", "s");
}

/// <summary>
/// Runs concurrent requests together. There is no timer: requests that arrive while every worker is busy form the
/// next group, so a lone request runs at once and groups grow only with load.
/// </summary>
internal sealed class GroupedWork<TInput, TResult>(string stage, int capacity, int workers, int maxGroup, Func<TInput[], Task<TResult[]>> run)
{
    private sealed record Item(TInput Input, CancellationToken Abandoned)
    {
        public long QueuedAt { get; } = Stopwatch.GetTimestamp();
        public TaskCompletionSource<TResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Queue<Item> _waiting = new();
    private readonly KeyValuePair<string, object?> _stage = new("stage", stage);
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stopping;
    private int _running;

    public Task StopAsync()
    {
        lock (_waiting)
        {
            _stopping = true;
            if (_running == 0) _drained.TrySetResult();
            return _drained.Task;
        }
    }

    /// <summary>Cancelling stops the wait. Work whose group has already started can still commit.</summary>
    public Task<TResult> RunAsync(TInput input, CancellationToken ct)
    {
        var item = new Item(input, ct);
        lock (_waiting)
        {
            if (_stopping || _waiting.Count >= capacity)
            {
                SubmissionMetrics.Rejected.Add(1, _stage);
                throw new SubmissionUnavailableException();
            }
            _waiting.Enqueue(item);
            SubmissionMetrics.Depth.Add(1, _stage);
            if (_running < workers)
            {
                _running++;
                // A worker serves many requests, so it must not inherit the trace of the one that started it.
                using (ExecutionContext.SuppressFlow()) _ = Task.Run(DrainAsync);
            }
        }
        return item.Result.Task.WaitAsync(ct);
    }

    private List<Item>? TakeGroup()
    {
        lock (_waiting)
        {
            var group = new List<Item>();
            while (group.Count < maxGroup && _waiting.TryDequeue(out var item))
            {
                SubmissionMetrics.Depth.Add(-1, _stage);
                if (item.Abandoned.IsCancellationRequested) item.Result.TrySetCanceled(item.Abandoned);
                else group.Add(item);
            }
            if (group.Count > 0) return group;

            // Retire under the enqueue lock so an arriving request always has a worker.
            _running--;
            if (_stopping && _running == 0) _drained.TrySetResult();
            return null;
        }
    }

    private async Task DrainAsync()
    {
        while (TakeGroup() is { } group)
        {
            foreach (var item in group)
                SubmissionMetrics.Wait.Record(Stopwatch.GetElapsedTime(item.QueuedAt).TotalSeconds, _stage);
            SubmissionMetrics.Size.Record(group.Count, _stage);
            var started = Stopwatch.GetTimestamp();
            await RunGroupAsync(group);
            SubmissionMetrics.Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, _stage);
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
