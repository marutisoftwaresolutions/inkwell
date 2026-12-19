using Blog.Core.Interfaces;
using Dapper;

namespace Blog.Infrastructure.Data.Repositories;

public class EndedSessionRepository : IEndedSessionRepository
{
    private readonly DapperContext _ctx;
    public EndedSessionRepository(DapperContext ctx) => _ctx = ctx;

    public async Task EndAsync(Guid sessionId, Guid userId, DateTime endedAtUtc)
    {
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync(@"
            IF NOT EXISTS (SELECT 1 FROM EndedSessions WHERE SessionId = @sessionId)
                INSERT INTO EndedSessions (SessionId, UserId, EndedAt) VALUES (@sessionId, @userId, @endedAtUtc)",
            new { sessionId, userId, endedAtUtc });
    }

    public async Task<bool> IsEndedAsync(Guid sessionId)
    {
        using var conn = _ctx.CreateConnection();
        return await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM EndedSessions WHERE SessionId = @sessionId", new { sessionId }) > 0;
    }

    public async Task<int> PruneAsync(DateTime olderThanUtc)
    {
        using var conn = _ctx.CreateConnection();
        return await conn.ExecuteAsync("DELETE FROM EndedSessions WHERE EndedAt < @olderThanUtc", new { olderThanUtc });
    }
}
