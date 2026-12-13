using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Wolverine.EntityFrameworkCore;
using Wolverine;

namespace Accounts.Api;

public static class AccountsSeed
{
    private static readonly string[] Names = ["alice", "bob", "carol", "dave", "erin", "frank", "grace"];

    internal static async Task RunAsync(IConfiguration configuration, string connection)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddMessaging<AccountsDbContext>(configuration, connection, "accounts");
        builder.Services.ConfigureWolverine(opts => opts.DisableAllExternalListeners = true);
        using var host = builder.Build();
        await host.Services.RequireCurrentSchemaAsync<AccountsDbContext>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await host.StartAsync(timeout.Token);
        try
        {
            await InsertAsync(host.Services, timeout.Token);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    public static async Task InsertAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<AccountsDbContext>>();
        var db = outbox.DbContext;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        for (var i = 0; i < Names.Length; i++)
        {
            var id = Guid.Parse($"00000000-0000-0000-0000-{i + 1:D12}");
            if (await db.InsertDemoUserAsync(id, Names[i], ct) == 1)
                await outbox.PublishAsync(new UserCreated(id));
        }
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }
}
