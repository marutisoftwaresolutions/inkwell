using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Dapper;

namespace Blog.Infrastructure.Data.Repositories;

public class ErrorLogRepository : IErrorLogRepository
{
    private readonly DapperContext _ctx;

    public ErrorLogRepository(DapperContext ctx) => _ctx = ctx;

    public async Task<bool> RecordAsync(ErrorLog e)
    {
        using var conn = _ctx.CreateConnection();
        // Upsert by Fingerprint so repeated/similar errors collapse into one counted group.
        // OUTPUT $action tells us whether this was an INSERT (new signature) or UPDATE (repeat).
        var action = await conn.ExecuteScalarAsync<string>(@"
            MERGE ErrorLogs AS t
            USING (SELECT @Fingerprint AS Fingerprint) AS s ON t.Fingerprint = s.Fingerprint
            WHEN MATCHED THEN UPDATE SET
                OccurrenceCount = t.OccurrenceCount + 1,
                LastSeenAt      = @Now,
                Method          = @Method,
                Path            = @Path,
                Message         = @Message,
                StackTrace      = @StackTrace,
                UserAgent       = @UserAgent,
                Referer         = @Referer,
                LastIpAddress   = @LastIpAddress
            WHEN NOT MATCHED THEN INSERT
                (Fingerprint, StatusCode, Method, Path, ExceptionType, Message, StackTrace,
                 UserAgent, Referer, LastIpAddress, OccurrenceCount, FirstSeenAt, LastSeenAt)
            VALUES
                (@Fingerprint, @StatusCode, @Method, @Path, @ExceptionType, @Message, @StackTrace,
                 @UserAgent, @Referer, @LastIpAddress, 1, @Now, @Now)
            OUTPUT $action;",
            new
            {
                e.Fingerprint, e.StatusCode, e.Method, e.Path, e.ExceptionType,
                e.Message, e.StackTrace, e.UserAgent, e.Referer, e.LastIpAddress,
                Now = DateTime.UtcNow
            });
        return string.Equals(action, "INSERT", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<int> RecordBatchAsync(IReadOnlyList<ErrorLogBatchItem> items)
    {
        if (items.Count == 0) return 0;
        using var conn = _ctx.CreateConnection();
        var created = 0;
        foreach (var item in items)
        {
            var e = item.Entry;
            var action = await conn.ExecuteScalarAsync<string>(@"
                MERGE ErrorLogs AS t
                USING (SELECT @Fingerprint AS Fingerprint) AS s ON t.Fingerprint = s.Fingerprint
                WHEN MATCHED THEN UPDATE SET
                    OccurrenceCount = t.OccurrenceCount + @Count,
                    LastSeenAt      = CASE WHEN @LastSeen > t.LastSeenAt THEN @LastSeen ELSE t.LastSeenAt END,
                    Method          = @Method,
                    Path            = @Path,
                    Message         = @Message,
                    StackTrace      = @StackTrace,
                    UserAgent       = @UserAgent,
                    Referer         = @Referer,
                    LastIpAddress   = @LastIpAddress
                WHEN NOT MATCHED THEN INSERT
                    (Fingerprint, StatusCode, Method, Path, ExceptionType, Message, StackTrace,
                     UserAgent, Referer, LastIpAddress, OccurrenceCount, FirstSeenAt, LastSeenAt)
                VALUES
                    (@Fingerprint, @StatusCode, @Method, @Path, @ExceptionType, @Message, @StackTrace,
                     @UserAgent, @Referer, @LastIpAddress, @Count, @FirstSeen, @LastSeen)
                OUTPUT $action;",
                new
                {
                    e.Fingerprint, e.StatusCode, e.Method, e.Path, e.ExceptionType,
                    e.Message, e.StackTrace, e.UserAgent, e.Referer, e.LastIpAddress,
                    Count = Math.Max(1, item.Count), FirstSeen = item.FirstSeenUtc, LastSeen = item.LastSeenUtc
                });
            if (string.Equals(action, "INSERT", StringComparison.OrdinalIgnoreCase)) created++;
        }
        return created;
    }

    /// <summary>Rows per delete: each is a short transaction, so recording errors is never held up for long.</summary>
    private const int PruneBatch = 5_000;

    public async Task<int> PruneAsync(DateTime lastSeenBeforeUtc, TimeSpan budget)
    {
        using var conn = _ctx.CreateConnection();
        var stopAt = DateTime.UtcNow + budget;
        var removed = 0;
        int batch;
        do
        {
            batch = await conn.ExecuteAsync("DELETE TOP (@Batch) FROM ErrorLogs WHERE LastSeenAt < @Cutoff",
                new { Batch = PruneBatch, Cutoff = lastSeenBeforeUtc }, commandTimeout: 120);
            removed += batch;
        } while (batch == PruneBatch && DateTime.UtcNow < stopAt);
        return removed;
    }

    public async Task<(IReadOnlyList<ErrorLog> Items, int Total)> GetPagedAsync(
        int page, int pageSize, int? statusCode, string? search)
    {
        using var conn = _ctx.CreateConnection();

        var where = new List<string>();
        var p = new DynamicParameters();
        if (statusCode.HasValue) { where.Add("StatusCode = @StatusCode"); p.Add("StatusCode", statusCode.Value); }
        if (!string.IsNullOrWhiteSpace(search))
        {
            where.Add("(Path LIKE @Search OR ExceptionType LIKE @Search OR Message LIKE @Search)");
            p.Add("Search", "%" + search.Trim() + "%");
        }
        var whereClause = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";

        p.Add("Offset", (page - 1) * pageSize);
        p.Add("PageSize", pageSize);

        var total = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM ErrorLogs {whereClause}", p);

        var items = (await conn.QueryAsync<ErrorLog>($@"
            SELECT * FROM ErrorLogs
            {whereClause}
            ORDER BY LastSeenAt DESC, OccurrenceCount DESC
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p)).ToList();

        return (items, total);
    }

    public async Task<ErrorStats> GetStatsAsync()
    {
        using var conn = _ctx.CreateConnection();
        var row = await conn.QuerySingleAsync<ErrorStats>(@"
            SELECT
                COUNT(1)                                                         AS TotalGroups,
                COALESCE(SUM(OccurrenceCount), 0)                                  AS TotalOccurrences,
                SUM(CASE WHEN StatusCode = 404 THEN 1 ELSE 0 END)                AS NotFoundGroups,
                SUM(CASE WHEN StatusCode >= 500 THEN 1 ELSE 0 END)               AS ServerErrorGroups
            FROM ErrorLogs;");
        return row;
    }
}
