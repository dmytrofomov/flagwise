using System.Net;
using BuildingBlocks.Contracts;
using Microsoft.EntityFrameworkCore;

namespace ForumReports.Tests;

public class ReportingTests : IAsyncLifetime
{
    private readonly ForumSystem _forum = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _forum.DisposeAsync();

    [Fact]
    public async Task Unknown_callers_cannot_post_or_report()
    {
        var author = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);
        var unknown = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Unauthorized, (await _forum.TryCreatePostAsync(unknown)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _forum.ReportAsync(unknown, post)).StatusCode);
        Assert.Equal(0, (await _forum.GetReportSummaryAsync(author)).DistinctReporters);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("User")]
    [InlineData("Support,User")]
    public async Task Report_details_require_the_support_role(string? role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/users/{Guid.NewGuid()}/reports");
        request.Headers.Add("X-User-Id", (await _forum.CreateUserAsync()).ToString());
        if (role is not null) request.Headers.Add("X-Role", role);
        using var response = await _forum.Reports.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Report_records_the_post_the_reason_and_the_posts_author()
    {
        var author = await _forum.CreateUserAsync();
        var reporter = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);

        var response = await _forum.ReportAsync(reporter, post, "offensive language");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var summary = await _forum.GetReportSummaryAsync(author);
        var report = Assert.Single(summary.Reports);
        Assert.Equal(reporter, report.ReporterId);
        Assert.Equal(author, report.ReportedUserId);
        Assert.Equal(post, report.PostId);
        Assert.Equal("offensive language", report.Reason);
        Assert.Equal(1, summary.DistinctReporters);
    }

    [Fact]
    public async Task Reporting_the_same_post_twice_does_not_increase_the_count()
    {
        var author = await _forum.CreateUserAsync();
        var reporter = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);

        var first = await _forum.ReportAsync(reporter, post);
        var second = await _forum.ReportAsync(reporter, post, "another reason");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var summary = await _forum.GetReportSummaryAsync(author);
        Assert.Equal(1, summary.DistinctReporters);
        Assert.Single(summary.Reports);
    }

    [Fact]
    public async Task Reporting_a_different_post_by_the_same_user_is_still_a_duplicate()
    {
        var author = await _forum.CreateUserAsync();
        var reporter = await _forum.CreateUserAsync();
        var firstPost = await _forum.CreatePostAsync(author, "first");
        var secondPost = await _forum.CreatePostAsync(author, "second");

        var first = await _forum.ReportAsync(reporter, firstPost);
        var second = await _forum.ReportAsync(reporter, secondPost);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var summary = await _forum.GetReportSummaryAsync(author);
        Assert.Equal(1, summary.DistinctReporters);
        using var body = System.Text.Json.JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(Assert.Single(summary.Reports).Id, body.RootElement.GetProperty("existingReportId").GetGuid());
    }

    [Fact]
    public async Task One_reporter_can_report_two_different_users()
    {
        var firstAuthor = await _forum.CreateUserAsync();
        var secondAuthor = await _forum.CreateUserAsync();
        var reporter = await _forum.CreateUserAsync();
        var firstPost = await _forum.CreatePostAsync(firstAuthor);
        var secondPost = await _forum.CreatePostAsync(secondAuthor);

        Assert.Equal(HttpStatusCode.Created, (await _forum.ReportAsync(reporter, firstPost)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _forum.ReportAsync(reporter, secondPost)).StatusCode);

        Assert.Equal(1, (await _forum.GetReportSummaryAsync(firstAuthor)).DistinctReporters);
        Assert.Equal(1, (await _forum.GetReportSummaryAsync(secondAuthor)).DistinctReporters);
    }

    [Fact]
    public async Task Simultaneous_duplicate_reports_are_stored_once()
    {
        var author = await _forum.CreateUserAsync();
        var reporter = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);

        // Concurrent requests can race past the initial duplicate check.
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => _forum.ReportAsync(reporter, post)));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(9, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        var summary = await _forum.GetReportSummaryAsync(author);
        Assert.Equal(1, summary.DistinctReporters);
        Assert.Single(summary.Reports);
    }

    // Concurrent submissions share one transaction. Each request must still get its own answer.
    [Fact]
    public async Task Grouped_submissions_are_answered_one_by_one_and_a_refused_one_does_not_fail_the_rest()
    {
        var authors = await _forum.CreateUsersAsync(3);
        var reporters = await _forum.CreateUsersAsync(12);
        var posts = new List<Guid>();
        foreach (var author in authors) posts.Add(await _forum.CreatePostAsync(author));

        // PostgreSQL text cannot hold a zero character, so this insert fails for the whole group it lands in.
        async Task<bool> RefusedAsync()
        {
            try { return (int)(await _forum.ReportAsync(authors[0], posts[1], "zero\0character")).StatusCode >= 500; }
            catch (DbUpdateException) { return true; }
            catch (Npgsql.PostgresException) { return true; }
        }
        var good = reporters.SelectMany(r => posts, (reporter, post) => (reporter, post)).ToArray();
        var twice = good.Concat(good).Select(g => Task.Run(() => _forum.ReportAsync(g.reporter, g.post))).ToArray();
        var refused = Enumerable.Range(0, 5).Select(_ => Task.Run(RefusedAsync)).ToArray();
        var unknown = Task.Run(() => _forum.ReportAsync(reporters[0], Guid.NewGuid()));

        var responses = await Task.WhenAll(twice);
        Assert.All(await Task.WhenAll(refused), Assert.True);
        Assert.Equal(HttpStatusCode.NotFound, (await unknown).StatusCode);
        for (var i = 0; i < good.Length; i++)
            Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict],
                new[] { responses[i].StatusCode, responses[i + good.Length].StatusCode }.Order());
        foreach (var author in authors)
        {
            var summary = await _forum.GetReportSummaryAsync(author);
            Assert.Equal(12, summary.DistinctReporters);
            Assert.Equal(reporters.Order(), summary.Reports.Select(r => r.ReporterId).Order());
        }
        await _forum.WaitUntilQuietAsync();
        Assert.Equal(36, _forum.Published<ReportSubmitted>().DistinctBy(r => r.ReportId).Count());
        Assert.Equal(36, _forum.Published<ReportSubmitted>().Count());
        Assert.Equal(3, _forum.Published<UserReportThresholdReached>().Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Report_without_a_reason_is_rejected(string? reason)
    {
        var author = await _forum.CreateUserAsync();
        var reporter = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);

        var response = await _forum.ReportAsync(reporter, post, reason);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, (await _forum.GetReportSummaryAsync(author)).DistinctReporters);
    }

    [Theory]
    [InlineData(500, HttpStatusCode.Created)]
    [InlineData(501, HttpStatusCode.BadRequest)]
    public async Task Reason_is_limited_to_500_characters(int length, HttpStatusCode expected)
    {
        var author = await _forum.CreateUserAsync();
        var reporter = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);

        var response = await _forum.ReportAsync(reporter, post, new string('x', length));

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData(5000, HttpStatusCode.Created)]
    [InlineData(5001, HttpStatusCode.BadRequest)]
    public async Task Post_content_is_limited_to_5000_characters(int length, HttpStatusCode expected)
    {
        var author = await _forum.CreateUserAsync();

        var response = await _forum.TryCreatePostAsync(author, new string('x', length));

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Report_for_an_unknown_post_is_rejected()
    {
        var reporter = await _forum.CreateUserAsync();

        var response = await _forum.ReportAsync(reporter, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task User_cannot_report_their_own_post()
    {
        var author = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);

        var response = await _forum.ReportAsync(author, post);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, (await _forum.GetReportSummaryAsync(author)).DistinctReporters);
    }

    [Fact]
    public async Task Anonymous_caller_cannot_report()
    {
        var author = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);

        var response = await _forum.ReportAsync(reporterId: null, post);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

public class BlockingTests : IAsyncLifetime
{
    private readonly ForumSystem _forum = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _forum.DisposeAsync();

    [Fact]
    public async Task Four_distinct_reporters_do_not_block_the_account()
    {
        var author = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);

        foreach (var reporter in await _forum.CreateUsersAsync(4))
        {
            Assert.Equal(HttpStatusCode.Created, (await _forum.ReportAsync(reporter, post)).StatusCode);
        }

        await _forum.WaitUntilQuietAsync();
        Assert.False((await _forum.GetReportSummaryAsync(author)).ThresholdReached);
        Assert.Equal(0, await ThresholdEventsAsync());
        Assert.False((await _forum.GetUserAsync(author)).IsBlocked);
    }

    [Fact]
    public async Task Fifth_distinct_reporter_blocks_the_account()
    {
        var author = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);

        foreach (var reporter in await _forum.CreateUsersAsync(5))
        {
            Assert.False((await _forum.GetUserAsync(author)).IsBlocked);
            Assert.Equal(HttpStatusCode.Created, (await _forum.ReportAsync(reporter, post)).StatusCode);
        }

        await _forum.WaitUntilBlockedEverywhereAsync(author);
        var user = await _forum.GetUserAsync(author);
        Assert.True(user.IsBlocked);
        Assert.NotNull(user.BlockedAtUtc);
        Assert.Equal(5, (await _forum.GetReportSummaryAsync(author)).DistinctReporters);
    }

    [Fact]
    public async Task Duplicate_reports_do_not_count_towards_the_threshold()
    {
        var author = await _forum.CreateUserAsync();
        var firstPost = await _forum.CreatePostAsync(author, "first");
        var secondPost = await _forum.CreatePostAsync(author, "second");
        var reporters = await _forum.CreateUsersAsync(4);

        // 4 distinct reporters, each reporting three times across two posts: 12 requests, count stays 4.
        foreach (var reporter in reporters)
        {
            await _forum.ReportAsync(reporter, firstPost);
            await _forum.ReportAsync(reporter, firstPost);
            await _forum.ReportAsync(reporter, secondPost);
        }

        await _forum.WaitUntilQuietAsync();
        Assert.Equal(4, (await _forum.GetReportSummaryAsync(author)).DistinctReporters);
        Assert.Equal(0, await ThresholdEventsAsync());
        Assert.False((await _forum.GetUserAsync(author)).IsBlocked);
    }

    [Fact]
    public async Task Simultaneous_reports_reach_the_threshold_exactly_once()
    {
        var author = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);
        var reporters = await _forum.CreateUsersAsync(8);

        var responses = await Task.WhenAll(reporters.Select(reporter => _forum.ReportAsync(reporter, post)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        await _forum.WaitUntilBlockedEverywhereAsync(author);
        Assert.Equal(8, (await _forum.GetReportSummaryAsync(author)).DistinctReporters);
        // Reports 6, 7 and 8 must not trigger the block again.
        Assert.Equal(1, await ThresholdEventsAsync());
    }

    [Fact]
    public async Task Blocked_user_can_neither_post_nor_report()
    {
        var author = await _forum.CreateUserAsync();
        var bystander = await _forum.CreateUserAsync();
        var post = await _forum.CreatePostAsync(author);
        var bystanderPost = await _forum.CreatePostAsync(bystander);
        foreach (var reporter in await _forum.CreateUsersAsync(5))
        {
            await _forum.ReportAsync(reporter, post);
        }

        await _forum.WaitUntilBlockedEverywhereAsync(author);

        Assert.Equal(HttpStatusCode.Forbidden, (await _forum.TryCreatePostAsync(author)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _forum.TryCreatePostAsync(author, " ")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _forum.ReportAsync(author, bystanderPost)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _forum.TryCreatePostAsync(bystander)).StatusCode);
    }

    [Fact]
    public async Task Redelivered_threshold_event_blocks_the_account_once_and_republishes_the_block()
    {
        var user = await _forum.CreateUserAsync();
        var envelope = new UserReportThresholdReached(user, 5);

        await _forum.DeliverAsync(envelope);
        var blockedAt = (await _forum.GetUserAsync(user)).BlockedAtUtc;
        await _forum.DeliverAsync(envelope);

        Assert.Equal(blockedAt, (await _forum.GetUserAsync(user)).BlockedAtUtc);
        await _forum.WaitUntilQuietAsync();
        var userBlockedEvents = _forum.Published<UserBlocked>().Where(e => e.UserId == user).ToArray();
        Assert.Equal(2, userBlockedEvents.Length);
        Assert.All(userBlockedEvents, e => Assert.Equal(blockedAt, e.BlockedAtUtc));
    }

    private async Task<int> ThresholdEventsAsync()
    {
        await _forum.WaitUntilQuietAsync();
        return _forum.Published<UserReportThresholdReached>().Count();
    }
}
