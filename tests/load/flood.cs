// High-rate load driver: dotnet run -c Release tests/load/flood.cs -- <reports/s> <seconds> [prepare-concurrency]
//
// Open model: every report has a fixed due time and latency counts from it, so a slow system cannot lower the load.
// Each author gets one post and five reports from five of the shared reporters; the fifth valid report blocks the author.
// Verdict latency is sampled on one author in SAMPLE. At the end every author must show exactly five
// distinct reporters and five valid reports, and be blocked: nothing lost, stuck or counted twice.
//
// Environment: ACCOUNTS, POSTS, REPORTS  comma-separated base URLs, used in turn (default: ports 5101, 5102, 5103)
//              SAMPLE (default 50), DRAIN seconds (default 60)
#:property PublishAot=false
#:property RestorePackagesWithLockFile=false
#:property ServerGarbageCollection=true

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

var rate = int.Parse(args[0]);
var seconds = int.Parse(args[1]);
var prepare = args.Length > 2 ? int.Parse(args[2]) : 64;
var accounts = Targets("ACCOUNTS", 5101);
var posts = Targets("POSTS", 5102);
var reports = Targets("REPORTS", 5103);
var sample = int.Parse(Environment.GetEnvironmentVariable("SAMPLE") ?? "50");
var drain = TimeSpan.FromSeconds(int.Parse(Environment.GetEnvironmentVariable("DRAIN") ?? "60"));
var run = Guid.NewGuid().ToString("N")[..8];
var turn = 0;
using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 512, PooledConnectionLifetime = Timeout.InfiniteTimeSpan })
{
    Timeout = TimeSpan.FromSeconds(30),
};

const int PerAuthor = 5;
var authorCount = Math.Max(1, rate * seconds / PerAuthor);
var clock = Stopwatch.StartNew();
var reporters = new Guid[PerAuthor];
for (var i = 0; i < PerAuthor; i++) reporters[i] = await CreateUserAsync($"f-{run}-r{i}");
var targets = new (Guid Author, Guid Post)[authorCount];
await Parallel.ForAsync(0, authorCount, new ParallelOptions { MaxDegreeOfParallelism = prepare }, async (i, _) =>
    targets[i].Author = await CreateUserAsync($"f-{run}-{i}"));
await Parallel.ForAsync(0, authorCount, new ParallelOptions { MaxDegreeOfParallelism = prepare }, async (i, _) =>
    targets[i].Post = await CreatePostAsync(targets[i].Author));
// The last post and reporter must reach Reports before the clock starts; the rest are older.
await Task.Delay(TimeSpan.FromSeconds(5));
Console.Error.WriteLine($"prepared {authorCount} posts in {clock.Elapsed.TotalSeconds:F0}s");

var total = authorCount * PerAuthor;
var latency = new double[total];
var errors = new ConcurrentDictionary<string, int>();
var verdicts = new ConcurrentBag<double>();
var blocks = new ConcurrentBag<double>();
var due0 = Stopwatch.GetTimestamp();
var samplers = new List<Task>();
var sends = new Task[total];
for (var i = 0; i < total; i++)
{
    var due = due0 + (long)(i * (double)Stopwatch.Frequency / rate);
    while (Stopwatch.GetTimestamp() < due) await Task.Delay(1);
    sends[i] = SubmitAsync(i, due);
    if (i % PerAuthor == PerAuthor - 1 && i / PerAuthor % sample == 0) samplers.Add(WatchAsync(targets[i / PerAuthor].Author, due));
}
await Task.WhenAll(sends);
var window = Stopwatch.GetElapsedTime(due0).TotalSeconds;
await Task.WhenAll(samplers);

// Exactness check over every author.
int wrong = 0, missing = 0, unblocked = 0;
var deadline = Stopwatch.StartNew();
await Parallel.ForAsync(0, authorCount, new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, _) =>
{
    while (true)
    {
        var (distinct, valid) = (-1, -1);
        try { (distinct, valid) = await SummaryAsync(targets[i].Author); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        if (distinct == PerAuthor && valid == PerAuthor && await IsBlockedAsync(targets[i].Author)) return;
        if (distinct > PerAuthor) { Interlocked.Increment(ref wrong); return; }
        if (deadline.Elapsed > drain) { Interlocked.Increment(ref (distinct == PerAuthor && valid == PerAuthor ? ref unblocked : ref missing)); return; }
        await Task.Delay(250);
    }
});

var failed = errors.Values.Sum();
// Percentiles over a long run hide when it was slow, so list every 10-second window above the HTTP gate.
foreach (var (window10, n) in latency.Chunk(rate * 10).Select((chunk, n) => (chunk.Order().ToArray(), n)))
    if (Pct(window10, 95) > 250) Console.Error.WriteLine($"slow window at {n * 10}s: p95 {Pct(window10, 95)} ms, max {Pct(window10, 100)} ms");
Array.Sort(latency);
var verdict = verdicts.Order().ToArray();
var block = blocks.Order().ToArray();
Console.WriteLine(JsonSerializer.Serialize(new
{
    target = rate, seconds, achieved = Math.Round((total - failed) / window, 1), reports = total, errors = failed,
    http_p50 = Pct(latency, 50), http_p95 = Pct(latency, 95), http_p99 = Pct(latency, 99),
    verdict_p50 = Pct(verdict, 50), verdict_p99 = Pct(verdict, 99), verdict_max = Pct(verdict, 100), verdict_samples = verdict.Length,
    block_p50 = Pct(block, 50), block_p99 = Pct(block, 99), block_max = Pct(block, 100), unblocked_authors = unblocked,
    incomplete_authors = missing, overcounted_authors = wrong, error_kinds = errors,
}));
return failed == 0 && missing == 0 && unblocked == 0 && wrong == 0 ? 0 : 1;

static string[] Targets(string name, int port) =>
    (Environment.GetEnvironmentVariable(name) ?? $"http://127.0.0.1:{port}").Split(',');

string Next(string[] urls) => urls[(uint)Interlocked.Increment(ref turn) % urls.Length];

static double Pct(double[] sorted, int p) =>
    sorted.Length == 0 ? -1 : Math.Round(sorted[Math.Min(sorted.Length - 1, sorted.Length * p / 100)]);

async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body, Guid? user)
{
    using var request = new HttpRequestMessage(method, url);
    if (body is not null) request.Content = JsonContent.Create(body);
    request.Headers.Add("X-Role", "Support");
    if (user is { } id) request.Headers.Add("X-User-Id", id.ToString());
    return await http.SendAsync(request);
}

static async Task<Guid> IdAsync(HttpResponseMessage response)
{
    using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    return json.RootElement.GetProperty("id").GetGuid();
}

async Task<Guid> CreateUserAsync(string name)
{
    using var response = await SendAsync(HttpMethod.Post, Next(accounts) + "/users", new { userName = name }, null);
    response.EnsureSuccessStatusCode();
    return await IdAsync(response);
}

async Task<Guid> CreatePostAsync(Guid author)
{
    for (var attempt = 0; ; attempt++)
    {
        using var response = await SendAsync(HttpMethod.Post, Next(posts) + "/posts",
            new { content = "https://example.org https://example.org https://example.org" }, author);
        if ((int)response.StatusCode == 401 && attempt < 300) { await Task.Delay(100); continue; } // UserCreated still on its way
        response.EnsureSuccessStatusCode();
        return await IdAsync(response);
    }
}

async Task SubmitAsync(int i, long due)
{
    var (_, post) = targets[i / PerAuthor];
    try
    {
        using var response = await SendAsync(HttpMethod.Post, Next(reports) + "/reports",
            new { postId = post, reason = "spam" }, reporters[i % PerAuthor]);
        if ((int)response.StatusCode != 201) errors.AddOrUpdate("HTTP " + (int)response.StatusCode, 1, (_, n) => n + 1);
    }
    catch (Exception ex) { errors.AddOrUpdate(ex.GetType().Name, 1, (_, n) => n + 1); }
    latency[i] = Stopwatch.GetElapsedTime(due).TotalMilliseconds;
}

async Task WatchAsync(Guid author, long due)
{
    while (Stopwatch.GetElapsedTime(due) < drain)
    {
        await Task.Delay(50);
        try
        {
            if ((await SummaryAsync(author)).Valid == PerAuthor) break;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
    }
    verdicts.Add(Stopwatch.GetElapsedTime(due).TotalMilliseconds);
    while (Stopwatch.GetElapsedTime(due) < drain && !await IsBlockedAsync(author)) await Task.Delay(50);
    blocks.Add(Stopwatch.GetElapsedTime(due).TotalMilliseconds);
}

async Task<bool> IsBlockedAsync(Guid author)
{
    try
    {
        using var response = await SendAsync(HttpMethod.Get, $"{Next(accounts)}/users/{author}", null, null);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        return json.RootElement.GetProperty("isBlocked").GetBoolean();
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
}

async Task<(int Distinct, int Valid)> SummaryAsync(Guid author)
{
    using var response = await SendAsync(HttpMethod.Get, $"{Next(reports)}/users/{author}/reports", null, null);
    response.EnsureSuccessStatusCode();
    using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    var valid = json.RootElement.GetProperty("reports").EnumerateArray().Count(r => r.GetProperty("status").GetString() == "valid");
    return (json.RootElement.GetProperty("distinctReporters").GetInt32(), valid);
}
