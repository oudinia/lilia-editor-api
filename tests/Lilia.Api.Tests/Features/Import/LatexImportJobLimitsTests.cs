using System.Diagnostics;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Lilia.Api.Features.Imports.Handlers;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// The tester's 5,000-block LaTeX import (4 Dec 2026, <c>stress-5000.tex</c>): the first attempt sat on "Processing document"
/// for ever, the second showed an empty review. The parse ran past Wolverine's default 60 s for a message; the message's
/// token was cancelled; the next database write threw, and so did the failure's own writes (with the same token): the job
/// stayed "processing" and the session "parsing", and the web, after 90 s, opened the review of a session with no blocks.
/// Now the handler has 20 minutes, the parse is bounded (10 minutes), a failure is always recorded with its reason, and an
/// import that reads no block fails saying so.
/// </summary>
public class LatexImportJobLimitsTests : IntegrationTestBase
{
    private const string UserId = "test_user_import_limits";
    private readonly ITestOutputHelper _out;

    public LatexImportJobLimitsTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private async Task<(Guid JobId, Guid SessionId)> SeedAsync(string source)
    {
        await using var db = CreateDbContext();
        if (!await db.Users.AnyAsync(u => u.Id == UserId)) await SeedUserAsync(UserId);
        var jobId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        db.Jobs.Add(new Job
        {
            Id = jobId, TenantId = UserId, UserId = UserId, JobType = JobTypes.Import, Status = JobStatus.Pending,
            SourceFormat = "latex", TargetFormat = "lilia", SourceFileName = "stress.tex", Direction = "INBOUND",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        db.ImportReviewSessions.Add(new ImportReviewSession
        {
            Id = sessionId, JobId = jobId, OwnerId = UserId, DocumentTitle = "stress", Status = "parsing", RawImportData = source,
            AutoFinalizeEnabled = false, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(30),
        });
        await db.SaveChangesAsync();
        return (jobId, sessionId);
    }

    private async Task RunAsync(Guid jobId, Guid sessionId)
    {
        using var scope = Fixture.Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ILatexImportJobExecutor>().RunAsync(jobId, sessionId);
    }

    /// <summary>A synthetic paper of <paramref name="sections"/> sections, each with 11 paragraphs, a subsection, 4
    /// numbered equations, a list and a cross-reference: 19 blocks a section (no user text).</summary>
    public static string StressSource(int sections)
    {
        var sb = new StringBuilder(@"\documentclass{article}
\usepackage{amsmath,amssymb}
\title{Stress test}
\author{Lilia tester}
\begin{document}
\maketitle
");
        var words = "lorem ipsum dolor sit amet consectetur adipiscing elit sed do eiusmod tempor incididunt ut labore".Split(' ');
        string Paragraph(int n) => string.Join(' ', Enumerable.Range(0, 60).Select(i => words[(i * 7 + n) % words.Length]))
            + $" with $a_{{{n}}} + b^{{{n}}} = c$ and \\textbf{{bold {n}}} and \\emph{{emphasis}}.";
        for (var s = 1; s <= sections; s++)
        {
            sb.Append($"\\section{{Section {s}}}\\label{{sec:{s}}}\n");
            for (var p = 0; p < 6; p++) sb.Append('\n').Append(Paragraph(s * 100 + p)).Append('\n');
            sb.Append($"\\subsection{{Subsection {s}.1}}\n");
            for (var p = 0; p < 5; p++) sb.Append('\n').Append(Paragraph(s * 100 + 50 + p)).Append('\n');
            for (var e = 0; e < 4; e++)
                sb.Append($"\\begin{{equation}}\\label{{eq:{s}-{e}}}\n  \\int_0^{{{s}}} x^{{{e}}}\\,dx = \\frac{{{s}^{{{e}+1}}}}{{{e}+1}}\n\\end{{equation}}\n");
            sb.Append("\\begin{itemize}\n  \\item first point\n  \\item second point\n\\end{itemize}\n");
            sb.Append($"\nSee Section~\\ref{{sec:{s}}} and Equation~\\eqref{{eq:{s}-0}}.\n");
        }
        return sb.Append(@"\end{document}").ToString();
    }

    [Fact]
    public void The_import_message_has_more_time_than_the_parse_it_waits_for()
    {
        var timeout = typeof(RunImportJobHandler).GetMethod(nameof(RunImportJobHandler.Handle))!
            .GetCustomAttribute<Wolverine.Attributes.MessageTimeoutAttribute>();
        timeout.Should().NotBeNull("without it Wolverine cancels the import after 60 s");
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        TimeSpan.FromSeconds(RunImportJobHandler.TimeoutSeconds).Should().BeGreaterThan(LatexImportJobExecutor.ParseLimit(config));
    }

    [Fact]
    public void A_cancelled_run_says_it_was_stopped_and_a_reasoned_failure_keeps_its_reason()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        LatexImportJobExecutor.FailureReason(new OperationCanceledException(), cancelled.Token).Should().StartWith("The import was stopped before it finished");
        LatexImportJobExecutor.FailureReason(new ImportFailedException("No content could be read."), default).Should().Be("No content could be read.");
    }

    [Theory]
    [InlineData("\\documentclass{article}\n\\begin{document}\n\\maketitle\n% nothing yet\n\\end{document}\n", false)]
    [InlineData("\\documentclass{article}\n\\begin{document}\nSome words.\n\\end{document}\n", true)]
    [InlineData("Some words without a preamble.", true)]
    [InlineData("\\begin{document}\\section{A}\\end{document}", true)]
    public void Text_in_the_body_is_what_must_give_blocks(string source, bool hasText) =>
        LatexImportJobExecutor.HasText(source).Should().Be(hasText);

    [Fact]
    public async Task An_empty_document_still_imports_and_a_failure_is_recorded_with_its_reason()
    {
        var (emptyJob, emptySession) = await SeedAsync("\\documentclass{article}\n\\begin{document}\n\\end{document}\n");
        await RunAsync(emptyJob, emptySession);
        await using (var db = CreateDbContext())
            (await db.Jobs.SingleAsync(j => j.Id == emptyJob)).Status.Should().Be(JobStatus.Completed, "an empty document is a legitimate import");

        // A failure inside the run (here: the session's source is gone) ends the job as Failed with the reason, and the
        // session cancelled, instead of "processing" for ever.
        var (jobId, sessionId) = await SeedAsync("Some words.");
        await using (var db = CreateDbContext())
            await db.ImportReviewSessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.RawImportData, ""));
        await FluentActions.Awaiting(() => RunAsync(jobId, sessionId)).Should().ThrowAsync<InvalidOperationException>();
        await using (var db = CreateDbContext())
        {
            var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
            job.Status.Should().Be(JobStatus.Failed);
            job.ErrorMessage.Should().Contain("has no raw import data");
            (await db.ImportReviewSessions.SingleAsync(s => s.Id == sessionId)).Status.Should().Be("cancelled");
        }
    }

    [Fact]
    [Trait("Category", "Nightly")]
    public async Task A_5000_block_file_imports_through_the_job_with_all_its_blocks()
    {
        var source = StressSource(265);
        var (jobId, sessionId) = await SeedAsync(source);
        var clock = Stopwatch.StartNew();
        await RunAsync(jobId, sessionId);
        _out.WriteLine($"{source.Length / 1024} KB of LaTeX imported in {clock.Elapsed.TotalSeconds:0.0} s");

        await using var db = CreateDbContext();
        (await db.Jobs.SingleAsync(j => j.Id == jobId)).Status.Should().Be(JobStatus.Completed);
        var blocks = await db.ImportBlockReviews.CountAsync(b => b.SessionId == sessionId);
        _out.WriteLine($"{blocks} blocks staged");
        blocks.Should().BeGreaterThan(4500);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(2));
    }
}
