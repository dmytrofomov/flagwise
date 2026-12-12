using Accounts.Api;
using ForumReports.BrokerTests;
using Microsoft.EntityFrameworkCore;
using Moderation.Api;
using Posts.Api;
using Reports.Api;

namespace ForumReports.Tests;

public class MigrationTests
{
    [Theory]
    [InlineData("accounts")]
    [InlineData("posts")]
    [InlineData("reports")]
    [InlineData("moderation")]
    public async Task Empty_database_migrates_to_current_model_and_restart_is_current(string service)
    {
        var connection = TestPostgres.NewDatabase(service);
        try
        {
            await using (var db = Create(service, connection))
            {
                await db.Database.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
                var migrations = db.Database.GetMigrations().ToArray();
                Assert.Single(migrations);
                Assert.Equal(migrations, await db.Database.GetAppliedMigrationsAsync());
            }

            await using var restarted = Create(service, connection);
            await restarted.Database.MigrateAsync();
            Assert.Empty(await restarted.Database.GetPendingMigrationsAsync());
            Assert.False(restarted.Database.HasPendingModelChanges());
        }
        finally
        {
            await TestPostgres.DropAsync(connection);
        }
    }

    private static DbContext Create(string service, string connection) => service switch
    {
        "accounts" => new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(connection).Options),
        "posts" => new PostsDbContext(new DbContextOptionsBuilder<PostsDbContext>().UseNpgsql(connection).Options),
        "reports" => new ReportsDbContext(new DbContextOptionsBuilder<ReportsDbContext>().UseNpgsql(connection).Options),
        _ => new ModerationDbContext(new DbContextOptionsBuilder<ModerationDbContext>().UseNpgsql(connection).Options),
    };
}
