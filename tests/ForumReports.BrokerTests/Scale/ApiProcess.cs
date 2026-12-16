using System.Diagnostics;
using BuildingBlocks.Messaging;

namespace ForumReports.BrokerTests.Scale;

internal sealed class ApiProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly bool _migrate;
    private readonly TaskCompletionSource<Uri> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<string> _tail = new();
    public HttpClient Http { get; } = new();

    public ApiProcess(string service, string connection, RabbitMqOptions broker, string modelUrl, bool migrate)
    {
        _migrate = migrate;
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { $"{service}.Api.dll", migrate ? "migrate" : "serve" }
        };
        var env = info.Environment;
        env["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        // Migrations always connect directly. Serving processes send EF traffic through PgBouncer when
        // one is configured, and keep Wolverine storage on the direct connection (ADR 0008).
        var pooled = migrate ? null : TestPostgres.Pooled(connection);
        env["ConnectionStrings__Db"] = pooled ?? connection;
        env["ConnectionStrings__Durability"] = connection + ";No Reset On Close=true";
        env["RabbitMq__Host"] = broker.Host;
        env["RabbitMq__Port"] = broker.Port.ToString();
        env["RabbitMq__User"] = broker.User;
        env["RabbitMq__Password"] = broker.Password;
        env["RabbitMq__QueuePrefix"] = broker.QueuePrefix;
        env["Messaging__Transport"] = "RabbitMQ";
        env["Reporting__RequireModeration"] = "true";
        // Recovery must come from the lease, without a new submission from the reconciler.
        env["Reporting__RedriveAfterSeconds"] = "240";
        env["Moderation__Model__BaseUrl"] = modelUrl;
        env["Moderation__Model__Model"] = "scale-test";
        env["Moderation__Model__ApiKey"] = "";
        env["Moderation__Model__TimeoutSeconds"] = "45";
        env["OTEL_EXPORTER_OTLP_ENDPOINT"] = "";
        env["Logging__LogLevel__Default"] = "Warning";
        env["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
        env["DOTNET_PROCESSOR_COUNT"] = "2";

        _process = new Process { StartInfo = info };
        _process.OutputDataReceived += Capture;
        _process.ErrorDataReceived += Capture;
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    private void Capture(object sender, DataReceivedEventArgs args)
    {
        if (args.Data is not { } line) return;
        const string prefix = "Now listening on: ";
        var index = line.IndexOf(prefix, StringComparison.Ordinal);
        if (index >= 0 && Uri.TryCreate(line[(index + prefix.Length)..], UriKind.Absolute, out var address))
            _listening.TrySetResult(address);
        lock (_tail)
        {
            if (_tail.Count == 20) _tail.Dequeue();
            _tail.Enqueue(line);
        }
    }

    public async Task WaitAsync(CancellationToken ct)
    {
        var exit = _process.WaitForExitAsync(ct);
        if (_migrate || await Task.WhenAny(_listening.Task, exit) == exit)
        {
            await exit;
            if (_migrate && _process.ExitCode == 0) return;
            lock (_tail) throw new InvalidOperationException(string.Join(Environment.NewLine, _tail));
        }

        Http.BaseAddress = await _listening.Task;
        while (true)
        {
            using var response = await Http.GetAsync("/health/ready", ct);
            if (response.IsSuccessStatusCode) return;
            await Task.Delay(150, ct);
        }
    }

    public async Task StopAsync(bool crash)
    {
        Assert.False(_process.HasExited, "Replica exited before the scale-in step.");
        if (crash || OperatingSystem.IsWindows())
            _process.Kill(entireProcessTree: true);
        else
        {
            using var signal = Process.Start("kill", $"-TERM {_process.Id}")!;
            await signal.WaitForExitAsync();
            Assert.Equal(0, signal.ExitCode);
        }
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
        if (!crash && !OperatingSystem.IsWindows()) Assert.Equal(0, _process.ExitCode);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited) await StopAsync(crash: true);
        Http.Dispose();
        _process.Dispose();
    }
}
