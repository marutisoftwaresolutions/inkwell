using Dapper;
using Microsoft.Extensions.Logging;

namespace Blog.Infrastructure.Data;

/// <summary>
/// Self-hosted sites only: hands every category, tag and series to the site owner (the first active Admin), so the
/// site has one shared set. Until 2026-12-13 the Desk filed each writer's categories, tags and series under that
/// writer while the public site read only the owner's, so a tag an Author created answered 404 and their posts
/// never reached an archive. Slugs are unique across each whole table, so reassigning the owner can never clash.
/// <para>
/// Runs at startup after the schema upgrade, never in cloud mode (where every account is its own site), and changes
/// nothing once the data is consistent. The same statement ships as
/// <c>DBScripts/2026-12-13_self-hosted-shared-taxonomy.sql</c>; <c>SiteScopeTests</c> keeps the two identical.
/// </para>
/// </summary>
public sealed class SiteTaxonomyAdoption
{
    public const string Sql = @"
DECLARE @Owner UNIQUEIDENTIFIER = (SELECT TOP 1 Id FROM Users WHERE Role = 'Admin' AND IsActive = 1 ORDER BY CreatedAt);
IF @Owner IS NOT NULL
BEGIN
    UPDATE Categories SET AuthorId = @Owner WHERE AuthorId IS NULL OR AuthorId <> @Owner;
    UPDATE Tags       SET AuthorId = @Owner WHERE AuthorId IS NULL OR AuthorId <> @Owner;
    UPDATE Series     SET AuthorId = @Owner WHERE AuthorId IS NULL OR AuthorId <> @Owner;
END
";

    private readonly DapperContext _context;
    private readonly ILogger<SiteTaxonomyAdoption> _logger;

    public SiteTaxonomyAdoption(DapperContext context, ILogger<SiteTaxonomyAdoption> logger)
    {
        _context = context;
        _logger = logger;
    }

    /// <summary>Returns the number of rows handed to the site owner (0 when nothing was stray).</summary>
    public async Task<int> RunAsync()
    {
        using var connection = _context.CreateConnection();
        var moved = await connection.ExecuteAsync(Sql);
        if (moved > 0)
            _logger.LogInformation("Self-hosted site: {Count} categories, tags or series filed under other accounts now belong to the site owner.", moved);
        return Math.Max(moved, 0);
    }
}
