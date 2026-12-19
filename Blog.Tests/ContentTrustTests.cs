using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Core.Services;
using Blog.Web.Services;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// Only an administrator's post or page body is stored as written; anyone else's is cleaned first.
/// Until 2026-11-29 every role's body was stored and shown raw, so an Author or Contributor could
/// save a script that ran in the browser of an administrator who opened the post.
/// </summary>
public class ContentTrustTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Hostile = "<p>Honest text.</p><script>fetch('/admin/users')</script><img src=\"x\" onerror=\"alert(1)\"><div x-data x-init=\"alert(2)\">More text.</div>";
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public ContentTrustTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    private static ClaimsPrincipal As(params string[] roles) =>
        new(new ClaimsIdentity(roles.Select(r => new Claim(ClaimTypes.Role, r)), "test"));

    [Theory]
    [InlineData("Editor")]
    [InlineData("Author")]
    [InlineData("Contributor")]
    [InlineData("SomeRoleAddedLater")]
    public void Every_role_but_Admin_has_its_body_cleaned(string role)
    {
        var post = new Post { Html = Hostile };
        Assert.True(ContentTrust.Apply(As(role), post));
        Assert.DoesNotContain("<script", post.Html);
        Assert.DoesNotContain("onerror", post.Html);
        Assert.DoesNotContain("x-init", post.Html);
        Assert.Contains("Honest text.", post.Html);
        Assert.Contains("More text.", post.Html);

        var page = new Page { Content = Hostile };
        Assert.True(ContentTrust.Apply(As(role), page));
        Assert.DoesNotContain("<script", page.Content);

        // Ordinary content is not reported as changed.
        var plain = new Post { Html = "<h2>Heading</h2><p>Text with a <a href=\"https://example.org\">link</a>.</p>" };
        Assert.False(ContentTrust.Apply(As(role), plain));
    }

    [Fact]
    public void An_administrator_and_nobody_else_keeps_the_body_as_written()
    {
        var post = new Post { Html = Hostile };
        Assert.False(ContentTrust.Apply(As("Admin"), post));
        Assert.Equal(Hostile, post.Html);

        // No role at all (a caller whose roles could not be read) is not trusted.
        var anonymous = new Post { Html = Hostile };
        Assert.True(ContentTrust.Apply(new ClaimsPrincipal(new ClaimsIdentity()), anonymous));
        Assert.DoesNotContain("<script", anonymous.Html);
    }

    [Theory]
    // file, then the save calls in it that store a body someone just supplied
    [InlineData("PostsController.cs", "_postService.CreatePostAsync(post,", "_postService.CreatePostAsync(copy,", "_postService.UpdatePostAsync(post,")]
    [InlineData("PagesController.cs", "_pages.CreateAsync(page)", "_pages.CreateAsync(copy)", "_pages.UpdateAsync(existing)", "_pages.UpdateAsync(page)")]
    [InlineData("Api/PostsApiController.cs", "_postService.CreatePostAsync(post,", "_postService.UpdatePostAsync(existing,")]
    [InlineData("Api/PagesApiController.cs", "_pages.CreateAsync(page)", "_pages.UpdateAsync(page)")]
    [InlineData("RevisionsController.cs", "_posts.UpdateAsync(post)", "_pages.UpdateAsync(page)")]
    public void Every_action_that_saves_a_body_cleans_it_on_the_line_before(string file, params string[] saves)
    {
        var lines = File.ReadAllLines(Path.Combine(new[] { ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Controllers" }.Concat(file.Split('/')).ToArray()));
        foreach (var save in saves)
        {
            var at = Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains(save)).ToList();
            Assert.True(at.Count >= 1, $"{file}: no call to {save} was found; the list in this test is out of date.");
            foreach (var i in at)
            {
                var variable = Regex.Match(save, @"\((\w+)").Groups[1].Value;
                Assert.True(lines[i - 1].Contains($"ContentTrust.Apply(User, {variable})"),
                    $"{file} line {i + 1}: {save} is not preceded by ContentTrust.Apply(User, {variable}).");
            }
        }
    }

    [Fact]
    public void The_two_status_only_saves_and_the_switch_of_editor_are_the_only_other_post_saves()
    {
        // A new way of saving a post body has to be added to the test above, not slip past it.
        var posts = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Controllers", "PostsController.cs"));
        Assert.Equal(3, Regex.Matches(posts, @"_posts\.UpdateAsync\(post\)").Count);     // editor switch (cleaned) + bulk publish and unpublish (status only)
        Assert.Equal(4, Regex.Matches(posts, @"ContentTrust\.Apply\(User, ").Count);
        var web = Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web");
        var savers = Directory.EnumerateFiles(web, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .Where(p => Regex.IsMatch(File.ReadAllText(p), @"_posts\.(CreateAsync|UpdateAsync)\(|_pages\.(CreateAsync|UpdateAsync)\(|\.CreatePostAsync\(|\.UpdatePostAsync\("))
            .Select(p => Path.GetFileName(p)).OrderBy(n => n).ToList();
        // The importer is Admin-only and has its own switch; starter sites are the platform's own content.
        Assert.Equal(new[] { "ImportProcessor.cs", "PagesApiController.cs", "PagesController.cs", "PostsApiController.cs", "PostsController.cs", "RevisionsController.cs", "StarterSiteService.cs" }, savers);
    }

    [Fact]
    public async Task An_author_saving_a_script_in_the_Desk_stores_none_and_is_told()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var roles = scope.ServiceProvider.GetRequiredService<IRoleRepository>();
        var auth = scope.ServiceProvider.GetRequiredService<AuthService>();

        var authorRole = await roles.GetByNameAsync("Author");
        if (authorRole is null) { _out.WriteLine("This database has no Author role; skipping."); return; }

        var tag = Guid.NewGuid().ToString("N")[..10];
        var email = $"zz-trust-{tag}@example.invalid";
        var title = "zz trust check " + tag;
        const string password = "Trust-Pass-1";
        var userId = await users.CreateAsync(new User { Email = email, Username = email, DisplayName = "Trust check", PasswordHash = auth.HashPassword(password), Role = "Author", IsActive = true });
        await roles.AssignRoleToUserAsync(userId, authorRole.Id);

        await using var conn = new SqlConnection(cs);
        try
        {
            const string token = "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"";
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            var signIn = await (await client.GetAsync("/account/login")).Content.ReadAsStringAsync();
            var signedIn = await client.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = Regex.Match(signIn, token).Groups[1].Value, ["email"] = email, ["password"] = password,
            }));
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);

            var editor = await client.GetAsync("/admin/posts/create");
            if (editor.StatusCode != HttpStatusCode.OK) { _out.WriteLine($"The Author role cannot open the editor here ({(int)editor.StatusCode}); skipping."); return; }
            var saved = await client.PostAsync("/admin/posts/create", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = Regex.Match(await editor.Content.ReadAsStringAsync(), token).Groups[1].Value,
                ["Title"] = title, ["Slug"] = "zz-trust-check-" + tag, ["Html"] = Hostile, ["submitAction"] = "draft",
            }));
            _out.WriteLine($"create answered {(int)saved.StatusCode} to {saved.Headers.Location}");

            var stored = await conn.ExecuteScalarAsync<string?>("SELECT Html FROM Posts WHERE Title = @title", new { title });
            Assert.True(stored is not null, "The post was not saved, so this test proved nothing.");
            Assert.DoesNotContain("<script", stored);
            Assert.DoesNotContain("onerror", stored);
            Assert.DoesNotContain("x-init", stored);
            Assert.Contains("Honest text.", stored);

            // The next page tells the writer something was removed.
            var next = await (await client.GetAsync(saved.Headers.Location?.ToString() ?? "/admin/posts")).Content.ReadAsStringAsync();
            Assert.Contains("Some HTML was removed", next);
        }
        finally
        {
            await conn.ExecuteAsync(@"DELETE FROM Revisions WHERE EntityId IN (SELECT Id FROM Posts WHERE AuthorId = @userId);
                                      DELETE FROM Posts WHERE AuthorId = @userId;
                                      DELETE FROM AuditLogs WHERE UserId = @userId OR EntityId = @id;
                                      DELETE FROM Users WHERE Id = @userId;", new { userId, id = userId.ToString() });
            _factory.Services.GetRequiredService<SignInThrottle>().Clear(email);
        }
    }
}
