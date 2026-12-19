using Blog.Core.Services;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// A database built from <c>init.sql</c> has every table's columns in the same order as the database
/// this suite runs against. On a developer machine that database is an upgraded install, whose order
/// is the order the migrations added columns in, so this catches a column that <c>init.sql</c> puts
/// somewhere else. The names-and-types comparison cannot see that, and it is not cosmetic: a backup
/// is compared row by row after a restore with an order-sensitive checksum, and at the v1.1.0 cut two
/// tables failed it for exactly this reason. Skips without a database or the right to create one.
/// </summary>
public class InitSqlColumnOrderTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string ScratchDb = "blog_ordertest";
    private const string Columns =
        "SELECT t.name AS TableName, c.name AS ColumnName FROM sys.columns c JOIN sys.tables t ON c.object_id = t.object_id ORDER BY t.name, c.column_id";

    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public InitSqlColumnOrderTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public async Task A_fresh_install_has_its_columns_in_the_same_order_as_this_database()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }

        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        var master = new SqlConnectionStringBuilder(cs) { InitialCatalog = "master" }.ConnectionString;
        var scratch = new SqlConnectionStringBuilder(cs) { InitialCatalog = ScratchDb }.ConnectionString;

        async Task DropAsync()
        {
            SqlConnection.ClearAllPools();
            await using var c = new SqlConnection(master);
            await c.ExecuteAsync($"IF DB_ID('{ScratchDb}') IS NOT NULL BEGIN ALTER DATABASE [{ScratchDb}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{ScratchDb}]; END");
        }

        try
        {
            await DropAsync();
            await using var c = new SqlConnection(master);
            await c.ExecuteAsync($"CREATE DATABASE [{ScratchDb}]");
        }
        catch (SqlException ex) { _out.WriteLine("This login cannot create a scratch database; skipping. " + ex.Message); return; }

        try
        {
            var script = await File.ReadAllTextAsync(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "DBScripts", "init.sql"));
            await using (var c = new SqlConnection(scratch))
            {
                await c.OpenAsync();
                foreach (var batch in SqlBatchSplitter.Split(script))
                    await c.ExecuteAsync(batch, commandTimeout: 300);
            }

            var fresh = await ReadAsync(scratch);
            var here = await ReadAsync(cs);

            var differences = new List<string>();
            foreach (var table in fresh.Keys.Intersect(here.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(t => t))
            {
                // Only columns both have: a missing or extra column is the fresh-install schema check's finding.
                var a = fresh[table].Where(col => here[table].Contains(col, StringComparer.OrdinalIgnoreCase)).ToList();
                var b = here[table].Where(col => fresh[table].Contains(col, StringComparer.OrdinalIgnoreCase)).ToList();
                if (!a.SequenceEqual(b, StringComparer.OrdinalIgnoreCase))
                    differences.Add($"{table}: init.sql gives [{string.Join(", ", a)}]; this database has [{string.Join(", ", b)}]");
            }

            _out.WriteLine($"{fresh.Count} tables compared.");
            Assert.True(fresh.Count > 20, "init.sql did not build the schema.");
            Assert.True(differences.Count == 0,
                "Column order differs between a fresh install and this database. In init.sql, add the column where an upgraded install has it (at the end, in the column top-up section):\n" + string.Join("\n", differences));
        }
        finally { await DropAsync(); }
    }

    private static async Task<Dictionary<string, List<string>>> ReadAsync(string connectionString)
    {
        await using var c = new SqlConnection(connectionString);
        var rows = await c.QueryAsync<(string TableName, string ColumnName)>(Columns);
        return rows.GroupBy(r => r.TableName, StringComparer.OrdinalIgnoreCase)
                   .ToDictionary(g => g.Key, g => g.Select(r => r.ColumnName).ToList(), StringComparer.OrdinalIgnoreCase);
    }
}
