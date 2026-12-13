using Accounts.Api;
using BuildingBlocks.Hosting;
using Microsoft.Extensions.Hosting;

namespace ForumReports.Tests;

public class ServiceHostTests
{
    [Theory]
    [InlineData("migrtae")]
    [InlineData("--migrate")]
    [InlineData("seed")]
    [InlineData("migrate unexpected")]
    [InlineData("seed unexpected")]
    public async Task Invalid_commands_fail_before_accessing_storage_or_starting_the_host(string input)
    {
        using var host = Host.CreateApplicationBuilder().Build();
        var result = await host.RunServiceAsync<AccountsDbContext>(input.Split(' '));
        Assert.Equal(2, result);
    }

    [Fact]
    public async Task Seed_only_runs_the_registered_operation()
    {
        using var host = Host.CreateApplicationBuilder().Build();
        var calls = 0;
        var result = await host.RunServiceAsync<AccountsDbContext>(["seed"],
            seed: () => { calls++; return Task.CompletedTask; },
            validateStartup: _ => throw new InvalidOperationException());

        Assert.Equal(0, result);
        Assert.Equal(1, calls);
    }
}
