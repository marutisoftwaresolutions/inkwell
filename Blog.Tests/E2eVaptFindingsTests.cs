using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// Faults found by the E2E + VAPT pass of 2026-12-13, each proven against a running copy before it was fixed:
/// an invite that reused a username, two post side panels that opened for any writer, and an anti-forgery
/// cookie sent without Secure over HTTPS.
/// </summary>
public class E2eVaptFindingsTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public E2eVaptFindingsTests(WebApplicationFactory<Program> factory) => _factory = factory;

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Blog.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts]));

    private static string Method(string src, string signature)
    {
        var start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        var next = src.IndexOf("[Http", start + signature.Length, StringComparison.Ordinal);
        return next < 0 ? src[start..] : src[start..next];
    }

    // Invited author@a.test and then author@b.test: both got the username "author" (the slug differed), so two
    // accounts shared a sign-in name. The second invite now takes its unique slug as the username.
    [Fact]
    public void Invite_never_reuses_an_existing_username()
    {
        var invite = Method(Read("Blog.Web", "Controllers", "UsersController.cs"), "public async Task<IActionResult> Invite(");
        var derive = invite.IndexOf("var username = email.Split('@')[0]", StringComparison.Ordinal);
        var check = invite.IndexOf("string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal);
        var fallback = invite.IndexOf("username = slug;", StringComparison.Ordinal);
        var create = invite.IndexOf("_users.CreateAsync(", StringComparison.Ordinal);
        Assert.True(derive >= 0 && check > derive && fallback > check && create > fallback,
            "Invite must check the derived username against existing accounts and fall back to the unique slug before creating the user.");
    }

    // An Author could open another writer's draft link suggestions and a published post's Search Console figures
    // by id. Both panels now require the post's author, an Editor or an Admin.
    [Theory]
    [InlineData("public async Task<IActionResult> LinkSuggestions(")]
    [InlineData("public async Task<IActionResult> SearchPerformance(")]
    public void Post_side_panels_open_only_for_the_author_an_editor_or_an_admin(string signature)
    {
        var src = Read("Blog.Web", "Controllers", "PostsController.cs");
        Assert.Contains("private bool MayOpen(Post post) =>", src);
        Assert.Contains("post.AuthorId == Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!) || User.IsInRole(\"Admin\") || User.IsInRole(\"Editor\")", src);
        Assert.Contains("if (!MayOpen(post)) return Forbid();", Method(src, signature));
    }

    // Over HTTPS in Production the anti-forgery cookie came back as "path=/; samesite=strict; httponly" with no
    // Secure flag (framework default). It now follows the sign-in cookie: Secure whenever the request is HTTPS.
    [Fact]
    public void Anti_forgery_cookie_is_secure_whenever_the_request_is_https()
    {
        var options = _factory.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;
        Assert.Equal(CookieSecurePolicy.SameAsRequest, options.Cookie.SecurePolicy);
    }
}
