using System.Net;
using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// What the importer notices about an export reaches the operator on the configure page, before anything is written.
/// Until 2026-12-13 the warnings were computed and thrown away (the upload only used Analyze to validate the file).
/// </summary>
public class ImportWarningsTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public ImportWarningsTests(WebApplicationFactory<Program> factory) => _factory = factory;

    // No rendered HTML (a Lexical body) and no site address in the settings: both Ghost warnings apply.
    private const string GhostWithoutHtmlOrUrl = """
{"db":[{"meta":{"version":"5.0"},"data":{"posts":[{"id":"w1","title":"Warned","slug":"zz-warned","type":"post","status":"draft",
"lexical":"{\"root\":{\"children\":[{\"type\":\"paragraph\",\"children\":[{\"type\":\"text\",\"text\":\"Body\"}]}]}}"}],
"tags":[],"posts_tags":[],"users":[]}}]}
""";

    private const string Wxr = """
<?xml version="1.0" encoding="UTF-8"?>
<rss version="2.0" xmlns:wp="http://wordpress.org/export/1.2/"><channel><title>x</title></channel></rss>
""";

    [Fact]
    public async Task The_configure_page_lists_the_importers_warnings_and_shows_nothing_when_there_are_none()
    {
        if (!TestDatabase.Available(_factory)) return;   // no database on this machine: skip
        using var factory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddAuthentication(AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName)
             .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AdminPagesSmokeTests.TestAdminAuthHandler>(AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName, _ => { });
            s.PostConfigure<Microsoft.AspNetCore.Authentication.AuthenticationOptions>(o =>
            {
                o.DefaultAuthenticateScheme = AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName;
                o.DefaultChallengeScheme = AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName;
            });
        }));
        using var scope = factory.Services.CreateScope();
        var admin = await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetFirstAdminAsync();
        if (admin is null) return;
        if (AdminPagesSmokeTests.TestAdminAuthHandler.UserId == Guid.Empty) AdminPagesSmokeTests.TestAdminAuthHandler.UserId = admin.Id;
        var me = AdminPagesSmokeTests.TestAdminAuthHandler.UserId;
        var jobs = scope.ServiceProvider.GetRequiredService<IImportJobRepository>();

        var ghostFile = Path.Combine(Path.GetTempPath(), $"warn-{Guid.NewGuid():N}.json");
        var wxrFile = Path.Combine(Path.GetTempPath(), $"warn-{Guid.NewGuid():N}.xml");
        await File.WriteAllTextAsync(ghostFile, GhostWithoutHtmlOrUrl);
        await File.WriteAllTextAsync(wxrFile, Wxr);
        var ghostJob = await jobs.CreateJobAsync(new ImportJob { OwnerId = me, Source = ImportSource.Ghost, FileName = "warned.json", FilePath = ghostFile, Status = ImportJobStatus.Analyzed });
        var wxrJob = await jobs.CreateJobAsync(new ImportJob { OwnerId = me, Source = ImportSource.WordPress, FileName = "plain.xml", FilePath = wxrFile, Status = ImportJobStatus.Analyzed });
        var goneJob = await jobs.CreateJobAsync(new ImportJob { OwnerId = me, Source = ImportSource.Ghost, FileName = "gone.json", FilePath = ghostFile + ".missing", Status = ImportJobStatus.Analyzed });
        try
        {
            var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

            var page = await client.GetAsync($"/admin/import/configure/{ghostJob}");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("id=\"import-warnings\"", html);
            Assert.Contains("aria-labelledby=\"import-warnings-title\"", html);
            Assert.Contains("does not record its site address", html);
            Assert.Contains("no finished HTML for its posts", html);

            var plain = await client.GetStringAsync($"/admin/import/configure/{wxrJob}");
            Assert.DoesNotContain("id=\"import-warnings\"", plain);

            // The uploaded file is gone: the page still renders, without warnings.
            var gone = await client.GetAsync($"/admin/import/configure/{goneJob}");
            Assert.Equal(HttpStatusCode.OK, gone.StatusCode);
            Assert.DoesNotContain("id=\"import-warnings\"", await gone.Content.ReadAsStringAsync());
        }
        finally
        {
            foreach (var id in new[] { ghostJob, wxrJob, goneJob }) await jobs.DeleteJobAsync(id, me);
            File.Delete(ghostFile);
            File.Delete(wxrFile);
        }
    }
}
