using Accounts.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Moderation.Api;
using Posts.Api;
using Reports.Api;

namespace Schema;

// Scaffolding only. No application host, credentials, broker or live database required.
public sealed class AccountsFactory : IDesignTimeDbContextFactory<AccountsDbContext>
{
    public AccountsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql().Options);
}

public sealed class PostsFactory : IDesignTimeDbContextFactory<PostsDbContext>
{
    public PostsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<PostsDbContext>().UseNpgsql().Options);
}

public sealed class ReportsFactory : IDesignTimeDbContextFactory<ReportsDbContext>
{
    public ReportsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ReportsDbContext>().UseNpgsql().Options);
}

public sealed class ModerationFactory : IDesignTimeDbContextFactory<ModerationDbContext>
{
    public ModerationDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ModerationDbContext>().UseNpgsql().Options);
}
