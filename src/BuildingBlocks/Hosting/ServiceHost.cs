using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace BuildingBlocks.Hosting;

public static class ServiceHost
{
    public static async Task<int> RunServiceAsync<TContext>(this IHost host, string[] args,
        Func<Task>? seed = null, Func<IServiceProvider, Task>? validateStartup = null) where TContext : DbContext
    {
        var usage = seed is null ? "Usage: [serve|migrate]" : "Usage: [serve|migrate|seed]";
        switch (args)
        {
            case ["migrate"]:
                await host.Services.MigrateAsync<TContext>();
                return 0;
            case ["seed"] when seed is not null:
                await seed();
                return 0;
            case []:
            case ["serve"]:
            case [var option, ..] when option.StartsWith("--", StringComparison.Ordinal)
                && option != "--help" && (option.Contains('=') || args.Length > 1):
                await host.Services.RequireCurrentSchemaAsync<TContext>();
                if (validateStartup is not null)
                    await validateStartup(host.Services);
                await host.RunAsync();
                return 0;
            case ["--help"] or ["-h"]:
                Console.WriteLine(usage);
                return 0;
            default:
                Console.Error.WriteLine(usage);
                return 2;
        }
    }
}
