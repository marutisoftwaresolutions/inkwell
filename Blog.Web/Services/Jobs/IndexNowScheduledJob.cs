using Blog.Core.Interfaces;
using Blog.Core.Services;

namespace Blog.Web.Services.Jobs;

/// <summary>
/// Sends scheduled posts to IndexNow when their time comes. A scheduled post goes live on read, with no save
/// and no request, so the Desk's submit never sees it. Each run covers the scheduled times since the previous
/// successful run (<see cref="IndexNowSchedule.Window"/>) and sends each post with its archives, exactly as a
/// publish in the Desk does.
///
/// Needs an address to send: the job does nothing unless <c>CanonicalHost</c> is set, and nothing in cloud mode,
/// where IndexNow is configured for one site only. Does nothing when IndexNow is off. Never throws for a
/// submission failure (<see cref="IndexNowService"/> swallows its own).
/// </summary>
public sealed class IndexNowScheduledJob : IScheduledJob
{
    public const string JobName = "indexnow-scheduled";

    private readonly IPostRepository _posts;
    private readonly IJobRunRepository _jobs;
    private readonly IndexNowService _indexNow;
    private readonly IConfiguration _config;

    public IndexNowScheduledJob(IPostRepository posts, IJobRunRepository jobs, IndexNowService indexNow, IConfiguration config)
    {
        _posts = posts;
        _jobs = jobs;
        _indexNow = indexNow;
        _config = config;
    }

    public string Name => JobName;
    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    public async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        if (string.Equals(_config["DeploymentMode"], "Cloud", StringComparison.OrdinalIgnoreCase))
            return "Skipped: IndexNow is sent for one site only, and this server runs in cloud mode.";
        var origin = IndexNowSchedule.Origin(_config["CanonicalHost"]);
        if (origin is null)
            return "Skipped: CanonicalHost is not set, so there is no site address to send scheduled posts with.";
        if (!await _indexNow.IsEnabledAsync())
            return "Skipped: IndexNow is off in Settings.";

        // The scheduler has already stamped this run's start, but the previous run's finish and outcome are still there.
        var previous = await _jobs.GetAsync(JobName);
        var now = DateTime.UtcNow;
        var (from, to) = IndexNowSchedule.Window(now, previous is { LastSucceeded: true } ? previous.LastFinishedAt : null);

        var sent = 0;
        foreach (var reached in await _posts.GetScheduledReachedAsync(from, to))
        {
            if (cancellationToken.IsCancellationRequested) break;
            var post = await _posts.GetByIdAsync(reached.Id, null);   // with its categories and tags
            if (post is null) continue;
            await _indexNow.SubmitPostAsync(origin, post);
            sent++;
        }
        return sent == 0
            ? "No scheduled post went live since the last run."
            : $"Sent {sent} scheduled post(s) that went live, with their archives.";
    }
}
