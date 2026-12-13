using JasperFx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Runtime;

namespace BuildingBlocks.Messaging;

public static class DatabaseSetup
{
    public static async Task MigrateAsync<T>(this IServiceProvider services, CancellationToken ct = default)
        where T : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<T>();
        await db.Database.MigrateAsync(ct);
        var runtime = scope.ServiceProvider.GetRequiredService<IWolverineRuntime>();
        await runtime.Storage.Admin.MigrateAsync(AutoCreate.CreateOrUpdate);
    }

    public static async Task RequireCurrentSchemaAsync<T>(this IServiceProvider services) where T : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<T>();
        if ((await db.Database.GetPendingMigrationsAsync()).Any())
            throw new InvalidOperationException($"Pending migrations for {typeof(T).Name}. Run 'migrate' first.");
    }
}
