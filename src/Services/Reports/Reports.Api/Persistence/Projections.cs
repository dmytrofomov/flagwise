using Microsoft.EntityFrameworkCore;

namespace Reports.Api;

public partial class ReportsDbContext
{
    internal Task<int> RememberPostAsync(Guid postId, Guid authorId, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "KnownPosts" ("PostId", "AuthorId") VALUES ({postId}, {authorId})
            ON CONFLICT ("PostId") DO NOTHING
            """, ct);

    /// <summary>Returns the users that were not known as blocked before.</summary>
    internal Task<List<Guid>> RememberBlockedUsersAsync(Guid[] userIds, CancellationToken ct) =>
        Database.SqlQuery<Guid>($"""
            INSERT INTO "BlockedUsers" ("UserId") SELECT id FROM unnest({userIds}) AS u(id) ORDER BY id
            ON CONFLICT ("UserId") DO NOTHING
            RETURNING "UserId" AS "Value"
            """).ToListAsync(ct);

    internal Task<int> RememberUserAsync(Guid userId, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"""
            INSERT INTO "KnownUsers" ("UserId") VALUES ({userId})
            ON CONFLICT ("UserId") DO NOTHING
            """, ct);
}
