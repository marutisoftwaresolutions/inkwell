namespace Blog.Core.Interfaces;

/// <summary>
/// Desk sign-ins that were ended with "Sign out" (see <see cref="Services.DeskSessionRules"/>). A copied cookie for an
/// ended sign-in is refused even though it has not expired.
/// </summary>
public interface IEndedSessionRepository
{
    /// <summary>Records one sign-in as ended. Recording the same session twice is harmless.</summary>
    Task EndAsync(Guid sessionId, Guid userId, DateTime endedAtUtc);

    /// <summary>True when this sign-in was ended.</summary>
    Task<bool> IsEndedAsync(Guid sessionId);

    /// <summary>Removes records older than the cut-off; their cookies are past the maximum age. Run by the scheduler.</summary>
    Task<int> PruneAsync(DateTime olderThanUtc);
}
