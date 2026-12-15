namespace ForumReports.Tests;

public class CoreTests
{
    [Fact]
    public async Task Registration_validates_before_writing_and_normalizes_the_name()
    {
        var store = new RegistrationStore();
        var register = new RegisterUser(store);
        Assert.Equal(RegistrationStatus.InvalidName, (await register.ExecuteAsync("  ", default)).Status);
        Assert.Null(store.Saved);
        var result = await register.ExecuteAsync("  alice ", default);
        Assert.Equal(RegistrationStatus.Created, result.Status);
        Assert.Equal("alice", store.Saved?.UserName);
        Assert.Same(result.User, store.Saved);
    }

    [Theory]
    [InlineData(false, true, PublicationStatus.UnknownAuthor)]
    [InlineData(true, true, PublicationStatus.Blocked)]
    [InlineData(true, false, PublicationStatus.InvalidContent)]
    public async Task Publication_checks_access_before_content(bool known, bool blocked, PublicationStatus expected)
    {
        var publish = new PublishPost(new PublicationStore(known, blocked));
        var result = await publish.ExecuteAsync(Guid.NewGuid(), " ", default);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Post);
    }

    [Theory]
    [InlineData(true, ReportStatus.Pending)]
    [InlineData(false, ReportStatus.Valid)]
    public async Task Submission_uses_the_projected_author_and_policy(bool moderated, string expected)
    {
        var author = Guid.NewGuid();
        var store = new SubmissionStore(author);
        var service = new ReportService(store, moderated, maxReasonLength: 4);
        var post = Guid.NewGuid();
        var result = await service.SubmitAsync(Guid.NewGuid(), post, " spam ", default);
        var report = Assert.IsType<Report>(result.Report);
        Assert.Equal(author, report.ReportedUserId);
        Assert.Equal(post, report.PostId);
        Assert.Equal("spam", report.Reason);
        Assert.Equal(expected, report.Status);
        Assert.Same(store.Saved, report);
    }

    [Fact]
    public async Task Self_report_never_reaches_the_write_operation()
    {
        var author = Guid.NewGuid();
        var store = new SubmissionStore(author);
        var result = await new ReportService(store, true, 10).SubmitAsync(author, Guid.NewGuid(), "spam", default);
        Assert.Equal(SubmitReportStatus.SelfReport, result.Status);
        Assert.Null(store.Saved);
    }

    [Theory]
    [InlineData(false, " ", true, false, SubmitReportStatus.ReporterUnknown)]
    [InlineData(true, " ", true, false, SubmitReportStatus.InvalidReason)]
    [InlineData(true, "spam", true, false, SubmitReportStatus.ReporterBlocked)]
    [InlineData(true, "spam", false, false, SubmitReportStatus.PostNotFound)]
    [InlineData(true, "spam", false, true, SubmitReportStatus.Duplicate)]
    public async Task Submission_rules_keep_their_order(
        bool known, string reason, bool blocked, bool postExists, SubmitReportStatus expected)
    {
        var existing = Guid.NewGuid();
        var store = new SubmissionStore(postExists ? Guid.NewGuid() : null, known, blocked, existing);
        var result = await new ReportService(store, true, 10).SubmitAsync(Guid.NewGuid(), Guid.NewGuid(), reason, default);
        Assert.Equal(expected, result.Status);
        Assert.Equal(expected == SubmitReportStatus.Duplicate ? existing : null, result.ExistingReportId);
        Assert.Null(store.Saved);
    }

    [Theory]
    [InlineData("valid", null)]
    [InlineData("valid", "unknown")]
    [InlineData("rejected", "R1")]
    [InlineData("other", null)]
    public void Model_verdict_must_match_the_rule(string verdict, string? rule) =>
        Assert.Throws<FormatException>(() => Assessment.FromModel(verdict, rule, "reason", "test"));

    private sealed class RegistrationStore : IRegistrationStore
    {
        public User? Saved { get; private set; }

        public Task<bool> TryRegisterAsync(User user, CancellationToken ct)
        {
            Saved = user;
            return Task.FromResult(true);
        }
    }

    private sealed class PublicationStore(bool known, bool blocked) : IPublicationStore
    {
        public Task<bool> IsKnownAsync(Guid authorId, CancellationToken ct) => Task.FromResult(known);
        public Task<bool> IsBlockedAsync(Guid authorId, CancellationToken ct) => Task.FromResult(blocked);
        public Task PublishAsync(Post post, CancellationToken ct) => throw new InvalidOperationException();
    }

    private sealed class SubmissionStore(Guid? author, bool known = true, bool blocked = false, Guid? existing = null)
        : IReportSubmissionStore
    {
        public Report? Saved { get; private set; }

        public Task<SubmissionFacts?> LoadFactsAsync(Guid reporterId, Guid postId, CancellationToken ct) =>
            Task.FromResult<SubmissionFacts?>(known ? new(blocked, author, existing) : null);

        public Task<SubmitReportResult> TrySubmitAsync(Report report, CancellationToken ct)
        {
            Saved = report;
            return Task.FromResult(new SubmitReportResult(SubmitReportStatus.Created, report));
        }
    }
}
