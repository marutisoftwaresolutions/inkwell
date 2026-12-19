using System.Net;
using System.Text.RegularExpressions;
using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// Four ways the post editor lost an author's work or changed a live page without saying so, found by
/// the review of 2026-11-29: "Save Draft" on a published post took it off the site with no warning;
/// editing the title of a published post rewrote its address; an address box dropped a hyphen as it
/// was typed; and a refused save came back with the categories, tags and schedule gone.
/// </summary>
public class PostEditorSourceTests
{
    private static string View(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Views" }.Concat(parts).ToArray()));

    [Fact]
    public void Every_address_box_uses_the_one_shared_behaviour()
    {
        var desk = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "wwwroot", "js", "inkwell-desk.js"));
        Assert.Contains("const bindSlug = (input, opts) =>", desk);
        Assert.Contains("slugify, bindSlug };", desk);
        // While typing, only the start is trimmed; the end is tidied when the box loses focus.
        var whileTyping = desk[desk.IndexOf("const whileTyping", StringComparison.Ordinal)..];
        whileTyping = whileTyping[..whileTyping.IndexOf('\n')];
        Assert.Contains(".replace(/^-+/, '')", whileTyping);
        Assert.DoesNotContain("-+$", whileTyping);
        Assert.Contains("input.addEventListener('blur'", desk);
        Assert.Contains("setSelectionRange(left, left)", desk);

        // No view keeps a copy of its own: each copy trimmed the trailing hyphen on every keystroke.
        var views = Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Views");
        var copies = Directory.EnumerateFiles(views, "*.cshtml", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains(".replace(/^-+|-+$/g")).Select(Path.GetFileName).ToList();
        Assert.True(copies.Count == 0, "Views with their own slug clean-up; use InkwellDesk.bindSlug: " + string.Join(", ", copies));

        foreach (var (file, follow) in new[]
        {
            (new[] { "Posts", "Create.cshtml" }, "follow: true"), (new[] { "Pages", "Create.cshtml" }, "follow: true"),
            (new[] { "Pages", "Edit.cshtml" }, "follow: false"), (new[] { "Categories", "Index.cshtml" }, "follow: true"), (new[] { "Tags", "Index.cshtml" }, "follow: true"),
        })
        {
            var view = View(file);
            Assert.Contains("InkwellDesk.bindSlug(", view);
            Assert.Contains(follow, view);
        }
    }

    [Fact]
    public void A_post_that_has_been_public_keeps_its_address_when_the_title_changes()
    {
        var edit = View("Posts", "Edit.cshtml");
        Assert.Contains("var slugFollowsTitle = Model.PublishedAt is null && Model.Status is", edit);
        Assert.Contains("follow:@(slugFollowsTitle ? \"true\" : \"false\")", edit);
        Assert.Contains("Editing the title does not change it.", edit);
        Assert.DoesNotContain("if(s&&!s.dataset.manual)s.value=this.value", edit);   // the old unconditional follow
    }

    [Fact]
    public void Saving_a_live_post_as_a_draft_says_what_happens_and_asks_first()
    {
        var edit = View("Posts", "Edit.cshtml");
        Assert.Contains("\"Unpublish and save as draft\"", edit);
        Assert.Contains("\"Unschedule and save as draft\"", edit);
        Assert.Contains("data-live=\"@(isLive ? \"true\" : \"false\")\"", edit);

        var handler = edit[edit.IndexOf("document.querySelector('button[value=\"draft\"]').addEventListener('click'", StringComparison.Ordinal)..];
        var ask = handler.IndexOf("await InkwellDialog.confirm(", StringComparison.Ordinal);
        var submit = handler.IndexOf("InkwellDesk.submit(f)", StringComparison.Ordinal);
        Assert.True(ask > 0 && ask < submit, "The confirmation must come before the form is submitted.");
        Assert.Contains("if(this.dataset.live==='true')", handler[..ask]);
        Assert.Contains("if(!go)return;", handler[ask..submit]);
        // Consequence copy: what is lost, what is kept, and the way to save without unpublishing.
        Assert.Contains("title:'Take this post off the site?'", handler);
        Assert.Contains("Your edits are saved.", handler);
        Assert.Contains("use Update instead", handler);
        Assert.Contains("action:'Unpublish and save'", handler);
        Assert.Contains("tone:'warning'", handler);
    }

    [Fact]
    public void Every_refused_save_goes_back_through_the_one_method_that_keeps_the_authors_choices()
    {
        var controller = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Controllers", "PostsController.cs"));
        Assert.Equal(4, Regex.Matches(controller, @"return await EditorAfterRefusalAsync\(post, userId, categoryIds, tagNames\);").Count);
        var method = controller[controller.IndexOf("private async Task<IActionResult> EditorAfterRefusalAsync", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("private void AddSaveError", StringComparison.Ordinal)];
        foreach (var kept in new[] { "ViewBag.Categories", "ViewBag.Tags", "ViewBag.SelectedCategoryIds", "ViewBag.SelectedTagNames", "ViewBag.DisplayTimeZone", "TimeZoneHelper.ToDisplay(post.ScheduledAt.Value" })
            Assert.Contains(kept, method);
        // The two actions no longer hand the editor back on their own.
        var create = controller[controller.IndexOf("public async Task<IActionResult> Create(Post post,", StringComparison.Ordinal)..];
        create = create[..create.IndexOf("[HttpPost(\"", StringComparison.Ordinal)];
        Assert.DoesNotContain("return View(post);", create);
    }
}

public class PostEditorFlowTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public PostEditorFlowTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    private HttpClient AdminClient() =>
        _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddAuthentication(AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName)
             .AddScheme<AuthenticationSchemeOptions, AdminPagesSmokeTests.TestAdminAuthHandler>(AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName, _ => { });
            s.PostConfigure<AuthenticationOptions>(o =>
            {
                o.DefaultAuthenticateScheme = AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName;
                o.DefaultChallengeScheme = AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName;
            });
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task The_editor_shows_the_right_button_and_a_refused_save_keeps_categories_tags_and_schedule()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        using var scope = _factory.Services.CreateScope();
        var admin = await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetFirstAdminAsync();
        if (admin is null) { _out.WriteLine("No admin in this database; skipping."); return; }
        AdminPagesSmokeTests.TestAdminAuthHandler.UserId = admin.Id;
        var posts = scope.ServiceProvider.GetRequiredService<IPostRepository>();

        await using var conn = new SqlConnection(cs);
        var categoryId = await conn.ExecuteScalarAsync<Guid?>("SELECT TOP 1 Id FROM Categories ORDER BY Name");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var liveSlug = "zz-editor-live-" + tag;
        var draftSlug = "zz-editor-draft-" + tag;
        var liveId = await posts.CreateAsync(new Post { Title = "zz editor live " + tag, Slug = liveSlug, Html = "<p>Live.</p>", Plaintext = "Live.", AuthorId = admin.Id, Status = PostStatus.Published, PublishedAt = DateTime.UtcNow.AddDays(-2) });
        var draftId = await posts.CreateAsync(new Post { Title = "zz editor draft " + tag, Slug = draftSlug, Html = "<p>Draft.</p>", Plaintext = "Draft.", AuthorId = admin.Id, Status = PostStatus.Draft });
        try
        {
            var client = AdminClient();

            // A published post: the draft button says what it does, and the address does not follow the title.
            var live = await (await client.GetAsync("/admin/posts/edit/" + liveId)).Content.ReadAsStringAsync();
            Assert.Contains("Unpublish and save as draft", live);
            Assert.Contains("data-live=\"true\"", live);
            Assert.Contains("follow:false", live);
            Assert.Contains("Changing this moves the page.", live);

            // A draft that was never public: plain "Save draft", and the address follows the title.
            var draft = await (await client.GetAsync("/admin/posts/edit/" + draftId)).Content.ReadAsStringAsync();
            Assert.Contains("Save draft", draft);
            Assert.DoesNotContain("Unpublish and save as draft", draft);
            Assert.Contains("data-live=\"false\"", draft);
            Assert.Contains("follow:true", draft);

            // A save that is refused (the address belongs to the other post) comes back with everything chosen.
            var token = Regex.Match(draft, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
            var form = new List<KeyValuePair<string, string>>
            {
                new("__RequestVerificationToken", token), new("Id", draftId.ToString()), new("Title", "zz editor draft " + tag + " edited"),
                new("Slug", liveSlug), new("Html", "<p>Draft, edited.</p>"), new("submitAction", "draft"),
                new("tagNames", "zz-keep-a-" + tag + ", zz-keep-b-" + tag), new("ScheduledAt", "2031-03-04T09:30"),
            };
            if (categoryId is not null) form.Add(new("categoryIds", categoryId.Value.ToString()));
            var refused = await client.PostAsync("/admin/posts/edit/" + draftId, new FormUrlEncodedContent(form));
            var html = await refused.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);   // the editor again, not a redirect
            Assert.Equal(draftSlug, await conn.ExecuteScalarAsync<string>("SELECT Slug FROM Posts WHERE Id = @draftId", new { draftId }));   // nothing was saved
            Assert.Contains("Another post already uses this address. Choose a different one.", html);
            Assert.Contains("zz-keep-a-" + tag, html);
            Assert.Contains("zz-keep-b-" + tag, html);
            if (categoryId is not null)
                Assert.Matches("window\\.selectedCategoryIds = \\[\"" + categoryId.Value + "\"\\]", html);
            Assert.Contains("value=\"2031-03-04T09:30\"", html);          // the time as typed, not shifted to UTC
            Assert.Contains("zz editor draft " + tag + " edited", html);   // and the edit itself
        }
        finally
        {
            await conn.ExecuteAsync(@"DELETE FROM Revisions WHERE EntityId IN (@liveId, @draftId);
                                      DELETE FROM PostCategories WHERE PostId IN (@liveId, @draftId); DELETE FROM PostTags WHERE PostId IN (@liveId, @draftId);
                                      DELETE FROM Posts WHERE Id IN (@liveId, @draftId);
                                      DELETE FROM Tags WHERE Name LIKE @tags;", new { liveId, draftId, tags = "zz-keep-%-" + tag });
        }
    }
}
