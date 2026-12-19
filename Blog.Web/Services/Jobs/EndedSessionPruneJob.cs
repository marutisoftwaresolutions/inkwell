using Blog.Core.Interfaces;
using Blog.Core.Services;

namespace Blog.Web.Services.Jobs;

/// <summary>Forgets ended Desk sign-ins once their cookies are past the maximum age and would be refused anyway.</summary>
public sealed class EndedSessionPruneJob : IScheduledJob
{
    private readonly IEndedSessionRepository _sessions;
    public EndedSessionPruneJob(IEndedSessionRepository sessions) => _sessions = sessions;

    public string Name => "ended-session-prune";
    public TimeSpan Interval => TimeSpan.FromHours(24);

    public async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        var removed = await _sessions.PruneAsync(DateTime.UtcNow - DeskSessionRules.KeepEndedFor);
        return $"Removed {removed} ended session record(s).";
    }
}
