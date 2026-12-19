using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// Every database-backed test leaves early when it cannot connect, which is right on a laptop without SQL
/// Server and wrong on the build server's database job: there a broken connection string or an empty
/// database would let several hundred tests "pass" by doing nothing. With INKWELL_TEST_REQUIRE_DATABASE=1
/// this test fails instead, naming what is missing.
/// </summary>
public class RequiredDatabaseTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public RequiredDatabaseTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    public void The_database_is_reachable_and_has_the_schema_when_the_run_requires_it()
    {
        if (!TestEnvironment.RequireDatabase) return;

        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection");
        Assert.False(string.IsNullOrWhiteSpace(cs), "INKWELL_TEST_REQUIRE_DATABASE is set but no ConnectionStrings:DefaultConnection is configured.");

        using var conn = new SqlConnection(new SqlConnectionStringBuilder(cs) { ConnectTimeout = 10 }.ConnectionString);
        try { conn.Open(); }
        catch (Exception ex) { Assert.Fail($"INKWELL_TEST_REQUIRE_DATABASE is set but the database cannot be reached: {ex.Message}"); }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sys.tables WHERE name IN (N'Posts', N'Users', N'Settings')";
        Assert.Equal(3, (int)cmd.ExecuteScalar()!);
    }

    [Fact]
    public void The_build_servers_database_job_sets_the_flag()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Blog.slnx"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        var yml = File.ReadAllText(Path.Combine(root!, ".github", "workflows", "build-and-test.yml"));
        Assert.Contains($"{TestEnvironment.RequireDatabaseVariable}: \"1\"", yml);
        // The job that runs without a database must not set it, or it would fail by design.
        var without = yml.IndexOf("without-database:", StringComparison.Ordinal);
        Assert.True(without > 0);
        Assert.DoesNotContain(TestEnvironment.RequireDatabaseVariable, yml[without..]);
    }
}
