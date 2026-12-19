using System.Text.RegularExpressions;
using Blog.Core.Services;
using Blog.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// The startup schema upgrade runs step by step, and a failed step is reported, not swallowed. It used to be
/// one batch with the default 30-second limit: the first failure skipped every later step, on every start,
/// and left one log line that the deployment check never matched ("Migration Error" was never written).
/// </summary>
public class MigrationStepsTests
{
    private static string UpgradeBatch()
    {
        var source = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Infrastructure", "Data", "MigrationService.cs"));
        var start = source.IndexOf("var sql = @\"", StringComparison.Ordinal) + "var sql = @\"".Length;
        var end = source.IndexOf("\n\";", start, StringComparison.Ordinal);
        Assert.True(start > 20 && end > start, "The upgrade batch was not found in MigrationService.cs.");
        return source[start..end].Replace("\"\"", "\"");
    }

    [Fact]
    public void The_real_upgrade_splits_into_its_statements_and_nothing_is_lost()
    {
        var batch = UpgradeBatch();
        var steps = MigrationSteps.Split(batch);
        Assert.True(steps.Count >= 80, $"Only {steps.Count} steps; the split is not finding the statements.");
        Assert.All(steps, s => Assert.Matches(@"^(\s*--[^\n]*\n)*\s*IF ", s.Sql));

        // Every line of the batch is in exactly one step, in order.
        static string Squash(string s) => Regex.Replace(s, @"\s+", " ").Trim();
        Assert.Equal(Squash(batch), Squash(string.Join("\n", steps.Select(s => s.Sql))));

        // Each multi-line block is whole: its BEGINs and ENDs pair up inside the step.
        foreach (var step in steps)
        {
            var code = string.Join("\n", step.Sql.Split('\n').Select(l => l.Split("--", 2)[0]));
            Assert.Equal(Regex.Matches(code, @"\bBEGIN\b", RegexOptions.IgnoreCase).Count, Regex.Matches(code, @"\bEND\b", RegexOptions.IgnoreCase).Count);
        }

        // Steps with a comment above them are named by it.
        Assert.Contains(steps, s => s.Name.StartsWith("Verdict roundup posts", StringComparison.Ordinal));
        Assert.Contains(steps, s => s.Name.StartsWith("IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'ErrorLogs')", StringComparison.Ordinal));
    }

    [Fact]
    public void A_comment_starts_the_step_below_it_and_one_line_statements_stand_alone()
    {
        var steps = MigrationSteps.Split("""
                    IF COL_LENGTH('A', 'X') IS NULL ALTER TABLE A ADD X INT NULL;
                    -- Second change
                    IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'B')
                    BEGIN
                        CREATE TABLE B (Id INT);
                        -- a comment inside the block stays inside it
                        IF 1 = 1 PRINT 'nested';
                    END
                    IF COL_LENGTH('A', 'Y') IS NULL ALTER TABLE A ADD Y INT NULL;
            """);
        Assert.Equal(3, steps.Count);
        Assert.StartsWith("IF COL_LENGTH('A', 'X')", steps[0].Name);
        Assert.Equal("Second change", steps[1].Name);
        Assert.Contains("CREATE TABLE B", steps[1].Sql);
        Assert.Contains("nested", steps[1].Sql);
        Assert.StartsWith("IF COL_LENGTH('A', 'Y')", steps[2].Name);
    }

    [Fact]
    public void A_statement_outside_an_IF_block_is_refused_rather_than_dropped()
    {
        Assert.Throws<InvalidOperationException>(() => MigrationSteps.Split("""
                UPDATE Posts SET ViewCount = 0;
                IF 1 = 1 PRINT 'x';
            """));
    }

    [Fact]
    public void Failures_reach_the_dashboard_and_the_deployment_check_looks_for_the_phrase_that_is_written()
    {
        var root = ListingHeadingSourceTests.RepoRoot();
        var service = File.ReadAllText(Path.Combine(root, "Blog.Infrastructure", "Data", "MigrationService.cs"));
        Assert.Contains("MigrationSteps.Split(sql)", service);
        Assert.Contains("commandTimeout: StepTimeoutSeconds", service);
        Assert.DoesNotContain("await Dapper.SqlMapper.ExecuteAsync(connection, sql);", service);
        // Every catch in the service records the failure.
        Assert.Equal(Regex.Matches(service, @"catch \(Exception ex\)").Count, Regex.Matches(service, @"Fail\(ex, ").Count);

        var program = File.ReadAllText(Path.Combine(root, "Blog.Web", "Program.cs"));
        Assert.Contains("migrator.Failures.Count > 0", program);
        Assert.Contains("The database upgrade did not finish", program);

        var docker = File.ReadAllText(Path.Combine(root, ".github", "workflows", "docker.yml"));
        Assert.Contains("grep -q \"" + MigrationService.FailureLogPhrase + "\"", docker);
        Assert.DoesNotContain("Migration Error", docker);
    }

    [Theory]
    [InlineData("IX_Comments_PostId_Status")]
    [InlineData("IX_Posts_Status_PublishedAt")]
    [InlineData("IX_PostTags_TagId")]
    [InlineData("IX_PostCategories_CategoryId")]
    public void Each_content_index_is_in_the_dated_script_the_startup_upgrade_and_init_sql(string index)
    {
        var root = ListingHeadingSourceTests.RepoRoot();
        Assert.Contains("CREATE INDEX " + index + " ON", File.ReadAllText(Path.Combine(root, "DBScripts", "2026-12-13_add-post-and-comment-indexes.sql")));
        Assert.Contains("CREATE INDEX " + index + " ON", File.ReadAllText(Path.Combine(root, "Blog.Infrastructure", "Data", "MigrationService.cs")));
        Assert.Contains("CREATE INDEX " + index + " ON", File.ReadAllText(Path.Combine(root, "DBScripts", "init.sql")));
    }

    [Theory]
    [InlineData("Blog.Infrastructure", "Data", "MigrationService.cs")]
    [InlineData("DBScripts", "init.sql", "")]
    [InlineData("DBScripts", "2026-10-05_create-and-seed-countries-timezones-date-locales.sql", "")]   // embedded: the startup upgrade runs it
    public void Every_table_the_schema_creates_is_in_the_dbo_schema(string folder, string file, string subFile)
    {
        // A host whose SQL user has another default schema (seen on shared hosting) would otherwise get
        // [thatuser].[Series] beside [dbo].[Posts], and code that names dbo explicitly would miss it.
        // The existence checks stay schema-agnostic on purpose, so a table already created elsewhere is not duplicated.
        var parts = new[] { ListingHeadingSourceTests.RepoRoot(), folder, file, subFile }.Where(p => p.Length > 0).ToArray();
        var source = File.ReadAllText(Path.Combine(parts));
        // Statements only: a line that starts with whitespace then CREATE TABLE (comments start with --).
        var creates = System.Text.RegularExpressions.Regex.Matches(source, @"^[ \t]*CREATE TABLE (?!#)(\S+)", System.Text.RegularExpressions.RegexOptions.Multiline);
        Assert.NotEmpty(creates);
        Assert.All(creates, m => Assert.StartsWith("dbo.", m.Groups[1].Value));
    }

    [Fact]
    public void Every_dated_script_since_v1_1_1_names_the_schema_of_the_tables_it_creates()
    {
        // Found by itself, so a new script cannot be forgotten. Older scripts stay as released.
        var folder = Path.Combine(ListingHeadingSourceTests.RepoRoot(), "DBScripts");
        var scripts = Directory.GetFiles(folder, "20*.sql").Where(f => string.CompareOrdinal(Path.GetFileName(f), "2026-12-13") >= 0).ToList();
        Assert.NotEmpty(scripts);
        var offenders = scripts.SelectMany(f => System.Text.RegularExpressions.Regex
                .Matches(File.ReadAllText(f), @"^[ \t]*CREATE TABLE (?!#|dbo\.)(\S+)", System.Text.RegularExpressions.RegexOptions.Multiline)
                .Select(m => Path.GetFileName(f) + ": " + m.Groups[1].Value)).ToList();
        Assert.True(offenders.Count == 0, "Write CREATE TABLE dbo.<name> in: " + string.Join(", ", offenders));
    }

    [Fact]
    public async Task One_failed_step_is_reported_and_the_rest_still_run()
    {
        // A database nobody can reach: every step fails and every failure is listed, nothing throws.
        var context = new DapperContext("Server=127.0.0.1,1;Database=none;User Id=x;Password=x;Connect Timeout=1;TrustServerCertificate=True;");
        var service = new MigrationService(context, NullLogger<MigrationService>.Instance);
        await service.RunAsync();
        Assert.NotEmpty(service.Failures);
        Assert.All(service.Failures, f => Assert.Contains(": ", f));
    }
}

/// <summary>On a real database: an older schema is brought up to date, and one step that cannot run does not stop the others.</summary>
public class MigrationUpgradeTests : Xunit.IClassFixture<Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>>
{
    private const string ScratchDb = "blog_migrationtest";
    private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _factory;
    private readonly Xunit.Abstractions.ITestOutputHelper _out;

    public MigrationUpgradeTests(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, Xunit.Abstractions.ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public async Task An_older_database_is_upgraded_and_a_blocked_step_does_not_stop_the_rest()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(_factory.Services)
            .GetConnectionString("DefaultConnection")!;
        var master = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(cs) { InitialCatalog = "master" }.ConnectionString;
        var scratch = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(cs) { InitialCatalog = ScratchDb }.ConnectionString;

        async Task Run(string connectionString, string sql)
        {
            await using var c = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
            await c.OpenAsync();
            foreach (var batch in SqlBatchSplitter.Split(sql))
            {
                await using var cmd = new Microsoft.Data.SqlClient.SqlCommand(batch, c) { CommandTimeout = 300 };
                await cmd.ExecuteNonQueryAsync();
            }
        }
        async Task<int> Count(string sql)
        {
            await using var c = new Microsoft.Data.SqlClient.SqlConnection(scratch);
            await c.OpenAsync();
            await using var cmd = new Microsoft.Data.SqlClient.SqlCommand(sql, c);
            return (int)(await cmd.ExecuteScalarAsync())!;
        }
        async Task Drop()
        {
            Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
            await Run(master, $"IF DB_ID('{ScratchDb}') IS NOT NULL BEGIN ALTER DATABASE [{ScratchDb}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{ScratchDb}]; END");
        }

        try { await Drop(); await Run(master, $"CREATE DATABASE [{ScratchDb}]"); }
        catch (Microsoft.Data.SqlClient.SqlException ex) { _out.WriteLine("This login cannot create a scratch database; skipping. " + ex.Message); return; }
        try
        {
            await Run(scratch, await File.ReadAllTextAsync(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "DBScripts", "init.sql")));

            // An install from before several releases: two tables and three columns missing, from early and late in
            // the upgrade. And one step that cannot run: a view already holds the name of a table it must create.
            await Run(scratch, @"
                DROP TABLE FormSubmissions; DROP TABLE Forms;
                ALTER TABLE Posts DROP COLUMN Markdown;
                DECLARE @dc sysname = (SELECT dc.name FROM sys.default_constraints dc JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id WHERE dc.parent_object_id = OBJECT_ID('Posts') AND c.name = 'EditorMode');
                IF @dc IS NOT NULL EXEC('ALTER TABLE Posts DROP CONSTRAINT [' + @dc + ']');
                ALTER TABLE Posts DROP COLUMN EditorMode;
                ALTER TABLE Users DROP COLUMN LicenseNumber;
                DROP INDEX IX_PostTags_TagId ON PostTags; DROP INDEX IX_Comments_PostId_Status ON Comments;
                DROP TABLE MenuItems;
                EXEC('CREATE VIEW MenuItems AS SELECT 1 AS Blocked');");

            var service = new MigrationService(new DapperContext(scratch), NullLogger<MigrationService>.Instance);
            await service.RunAsync();
            foreach (var failure in service.Failures) _out.WriteLine("failed: " + failure);

            // The blocked step, and only it, is reported, by name.
            var failed = Assert.Single(service.Failures);
            Assert.Contains("MenuItems", failed);

            // Everything after it still ran: the last tables of the upgrade and columns from both ends are back.
            Assert.Equal(1, await Count("SELECT COUNT(*) FROM sys.tables WHERE name = 'FormSubmissions'"));
            Assert.Equal(1, await Count("SELECT COUNT(*) FROM sys.tables WHERE name = 'Forms'"));
            Assert.Equal(1, await Count("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Posts') AND name IN ('Markdown')"));
            Assert.Equal(1, await Count("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Posts') AND name IN ('EditorMode')"));
            Assert.Equal(1, await Count("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Users') AND name = 'LicenseNumber'"));
            Assert.Equal(2, await Count("SELECT COUNT(*) FROM sys.indexes WHERE name IN ('IX_PostTags_TagId', 'IX_Comments_PostId_Status')"));   // the last steps of all

            // And a second start on the finished schema changes nothing and fails nothing (once the obstacle is gone).
            await Run(scratch, "DROP VIEW MenuItems;");
            var again = new MigrationService(new DapperContext(scratch), NullLogger<MigrationService>.Instance);
            await again.RunAsync();
            Assert.Empty(again.Failures);
            Assert.Equal(1, await Count("SELECT COUNT(*) FROM sys.tables WHERE name = 'MenuItems'"));
        }
        finally { await Drop(); }
    }
}
