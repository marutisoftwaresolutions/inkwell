using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

[assembly: HostingStartup(typeof(Blog.Tests.RepositorySettingsOnly))]

namespace Blog.Tests;

/// <summary>Settings every test host shares, applied before the first host is built.</summary>
internal static class TestEnvironment
{
    /// <summary>
    /// Set to <c>1</c> to run the suite the way a fresh clone and the build server see it: the local
    /// settings files (<c>appsettings.json</c>, <c>appsettings.Development.json</c>, never in the
    /// repository) are not read, so configuration comes only from what the repository holds plus
    /// environment variables. See "Run the tests without your local settings" in CONTRIBUTING.md.
    /// </summary>
    internal const string RepositorySettingsVariable = "INKWELL_TEST_REPOSITORY_SETTINGS";

    /// <summary>
    /// Set to <c>1</c> where a database is meant to be present (the build server's database job). Database-backed
    /// tests still leave early when they cannot connect, but <see cref="RequiredDatabaseTests"/> then fails, so a
    /// run cannot report green while every database test quietly did nothing.
    /// </summary>
    internal const string RequireDatabaseVariable = "INKWELL_TEST_REQUIRE_DATABASE";

    internal static bool RequireDatabase =>
        Environment.GetEnvironmentVariable(RequireDatabaseVariable) is "1" or "true" or "True";

    internal static bool RepositorySettingsOnly =>
        Environment.GetEnvironmentVariable(RepositorySettingsVariable) is "1" or "true" or "True";

    /// <summary>Set to <c>1</c> to let test hosts use the SMTP server from the local settings (off by default).</summary>
    internal const string RealMailVariable = "INKWELL_TEST_REAL_MAIL";

    internal static bool SendRealMail =>
        Environment.GetEnvironmentVariable(RealMailVariable) is "1" or "true" or "True";

    [ModuleInitializer]
    internal static void Init()
    {
        // The image-copy backfill (ADR-0032) re-encodes every upload; a test host that lives past the scheduler's
        // start-up delay must not spend minutes on it or write files into the dev uploads folder.
        Environment.SetEnvironmentVariable("ResponsiveImages__Backfill", "false");

        // No test host sends mail through the SMTP server in the local settings. A test that makes a page answer 500
        // set off the Error Monitor's alert mail through the developer's real server (2026-12-13). Tests that check
        // mail swap in a recording IEmailService, which this does not affect. A blank Host is the mailer's own "not
        // set up" state; a single space, because Windows deletes a variable set to an empty string.
        if (!SendRealMail)
            Environment.SetEnvironmentVariable("Smtp__Host", " ");

        // Every test host is built by Program itself, so the one place to take the local settings files

        // Every test host is built by Program itself, so the one place to take the local settings files
        // out for all of them is a hosting startup, which ASP.NET Core runs while the host is being built.
        if (RepositorySettingsOnly)
            Environment.SetEnvironmentVariable("ASPNETCORE_HOSTINGSTARTUPASSEMBLIES", typeof(TestEnvironment).Assembly.GetName().Name);
    }
}

/// <summary>Removes the local settings files from a test host's configuration; only loaded on request.</summary>
public sealed class RepositorySettingsOnly : IHostingStartup
{
    public void Configure(IWebHostBuilder builder)
    {
        if (!TestEnvironment.RepositorySettingsOnly) return;
        builder.ConfigureAppConfiguration((_, config) =>
        {
            foreach (var source in config.Sources.OfType<JsonConfigurationSource>().Where(IsLocalSettingsFile).ToList())
                config.Sources.Remove(source);

            // With no connection string the app falls back to SQL Server LocalDB, and on a Windows machine
            // that has it the first-run setup would create a database there. "No database" has to mean none,
            // so the run points at an address nothing listens on; an environment variable still wins.
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")))
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = NoDatabase });
        });
    }

    internal const string NoDatabase = "Server=127.0.0.1,1;Database=none;User Id=x;Password=x;Connect Timeout=1;TrustServerCertificate=True;";

    internal static bool IsLocalSettingsFile(FileConfigurationSource source)
    {
        var name = Path.GetFileName(source.Path ?? "");
        return name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("appsettings.example.json", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Four tests passed on the developer's machine and failed on the first build-server run because a key
/// existed only in the untracked settings file. The repository-settings mode makes that visible before
/// a push; these prove the mode does what it says when it is on, and changes nothing when it is off.
/// </summary>
public class RepositorySettingsModeTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public RepositorySettingsModeTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public void In_repository_settings_mode_no_local_settings_file_is_read()
    {
        var root = (IConfigurationRoot)_factory.Services.GetRequiredService<IConfiguration>();
        var localFiles = root.Providers.OfType<JsonConfigurationProvider>()
            .Where(p => RepositorySettingsOnly.IsLocalSettingsFile(p.Source))
            .Select(p => p.Source.Path)
            .ToList();

        if (!TestEnvironment.RepositorySettingsOnly)
        {
            _out.WriteLine($"{TestEnvironment.RepositorySettingsVariable} is not set; local settings files in use: {localFiles.Count}.");
            return;
        }
        Assert.Empty(localFiles);
    }

    [Fact]
    public void Test_hosts_never_reach_the_mail_server_in_the_local_settings()
    {
        // 2026-12-13: a test that made a page answer 500 sent the Error Monitor's alert through the developer's
        // real SMTP server. Every test host now sees outgoing mail as not set up, unless a run opts in.
        if (TestEnvironment.SendRealMail)
        {
            _out.WriteLine($"{TestEnvironment.RealMailVariable} is set; test hosts may send real mail.");
            return;
        }
        Assert.True(string.IsNullOrWhiteSpace(_factory.Services.GetRequiredService<IConfiguration>()["Smtp:Host"]));
        using var scope = _factory.Services.CreateScope();
        Assert.False(scope.ServiceProvider.GetRequiredService<Blog.Core.Interfaces.IEmailService>().IsConfigured);
        var contributing = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "CONTRIBUTING.md"));
        Assert.Contains(TestEnvironment.RealMailVariable, contributing);
    }

    [Fact]
    public void The_mode_is_documented_and_never_touches_the_example_file()
    {
        var contributing = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "CONTRIBUTING.md"));
        Assert.Contains(TestEnvironment.RepositorySettingsVariable, contributing);
        Assert.False(RepositorySettingsOnly.IsLocalSettingsFile(new JsonConfigurationSource { Path = "appsettings.example.json" }));
        Assert.True(RepositorySettingsOnly.IsLocalSettingsFile(new JsonConfigurationSource { Path = "appsettings.json" }));
        Assert.True(RepositorySettingsOnly.IsLocalSettingsFile(new JsonConfigurationSource { Path = "appsettings.Development.json" }));
        Assert.False(RepositorySettingsOnly.IsLocalSettingsFile(new JsonConfigurationSource { Path = "secrets.json" }));
    }
}
