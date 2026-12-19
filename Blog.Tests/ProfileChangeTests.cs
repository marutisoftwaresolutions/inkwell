using System.Net;
using System.Text.RegularExpressions;
using Blog.Core.Domain;
using Blog.Core.Interfaces;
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
/// Changing the address an account signs in with, or its password, needs the current password. Until
/// 2026-11-29 the Profile page asked for neither: anyone at a signed-in browser, or a script running in
/// that session, could set both and keep the account, and the change left no audit entry.
/// </summary>
public class ProfileChangeTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Token = "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"";
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public ProfileChangeTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public async Task Email_and_password_change_only_with_the_current_password_and_are_audited()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;

        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var auth = scope.ServiceProvider.GetRequiredService<AuthService>();
        var keys = scope.ServiceProvider.GetRequiredService<IApiKeyRepository>();

        var tag = Guid.NewGuid().ToString("N")[..10];
        var email = $"zz-profile-{tag}@example.invalid";
        var moved = $"zz-profile-moved-{tag}@example.invalid";
        const string start = "Start-Pass-1", next = "Next-Pass-22";
        var userId = await users.CreateAsync(new User
        {
            Email = email, Username = email, DisplayName = "Profile check", PasswordHash = auth.HashPassword(start), Role = "Author", IsActive = true,
        });
        var (key, prefix) = ApiKeyFormat.Generate();
        await keys.CreateAsync(new ApiKey { UserId = userId, Name = "zz profile check", Prefix = prefix, KeyHash = ApiKeyFormat.Hash(key), Scopes = ApiKeyFormat.JoinScopes(["read"]) });

        await using var conn = new SqlConnection(cs);
        try
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            var signIn = await (await client.GetAsync("/account/login")).Content.ReadAsStringAsync();
            var signedIn = await client.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = Regex.Match(signIn, Token).Groups[1].Value, ["email"] = email, ["password"] = start,
            }));
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);

            async Task<(HttpStatusCode Status, string Html)> Save(string newEmail, string displayName, string? newPassword, string? currentPassword)
            {
                var page = await (await client.GetAsync("/account/profile")).Content.ReadAsStringAsync();
                var form = new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = Regex.Match(page, Token).Groups[1].Value, ["displayName"] = displayName, ["email"] = newEmail,
                };
                if (newPassword is not null) form["newPassword"] = newPassword;
                if (currentPassword is not null) form["currentPassword"] = currentPassword;
                var response = await client.PostAsync("/account/profile", new FormUrlEncodedContent(form));
                return (response.StatusCode, await response.Content.ReadAsStringAsync());
            }
            Task<string> EmailNow() => conn.ExecuteScalarAsync<string>("SELECT Email FROM Users WHERE Id = @userId", new { userId })!;
            Task<string> HashNow() => conn.ExecuteScalarAsync<string>("SELECT PasswordHash FROM Users WHERE Id = @userId", new { userId })!;
            var originalHash = await HashNow();

            // The form offers the field and says when it is needed.
            Assert.Contains("name=\"currentPassword\"", await (await client.GetAsync("/account/profile")).Content.ReadAsStringAsync());

            // No current password: neither the address nor the password moves, and the page says why.
            var noPassword = await Save(moved, "Profile check", next, null);
            Assert.Equal(HttpStatusCode.OK, noPassword.Status);
            Assert.Contains("Enter your current password", noPassword.Html);
            Assert.Equal(email, await EmailNow());
            Assert.Equal(originalHash, await HashNow());

            // A wrong one: the same, for an email change alone and for a password change alone.
            Assert.Contains("not your current password", (await Save(moved, "Profile check", null, "Wrong-Pass-9")).Html);
            Assert.Contains("not your current password", (await Save(email, "Profile check", next, "Wrong-Pass-9")).Html);
            Assert.Equal(email, await EmailNow());
            Assert.Equal(originalHash, await HashNow());

            // Everything else on the page still saves without it.
            var nameOnly = await Save(email, "Profile check renamed", null, null);
            Assert.Equal(HttpStatusCode.Redirect, nameOnly.Status);
            Assert.Equal("Profile check renamed", await conn.ExecuteScalarAsync<string>("SELECT DisplayName FROM Users WHERE Id = @userId", new { userId }));

            // With the current password both change; the API key made under the old password is revoked; both are in the audit trail.
            var changed = await Save(moved, "Profile check renamed", next, start);
            Assert.Equal(HttpStatusCode.Redirect, changed.Status);
            Assert.Equal(moved, await EmailNow());
            Assert.NotEqual(originalHash, await HashNow());
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ApiKeys WHERE UserId = @userId AND RevokedAt IS NOT NULL", new { userId }));
            var audit = (await conn.QueryAsync<(string Action, string? OldValues, string? NewValues)>(
                "SELECT Action, OldValues, NewValues FROM AuditLogs WHERE EntityId = @id", new { id = userId.ToString() })).ToList();
            Assert.Contains(audit, a => a.Action == AuditActions.AuthPasswordChanged);
            var profile = audit.Last(a => a.Action == AuditActions.UserProfileUpdated);
            Assert.Contains(email, profile.OldValues);
            Assert.Contains(moved, profile.NewValues);
            Assert.DoesNotContain(audit, a => (a.OldValues + a.NewValues).Contains(next) || (a.OldValues + a.NewValues).Contains(start));   // never a password
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM AuditLogs WHERE EntityId = @id OR UserId = @userId; DELETE FROM ApiKeys WHERE UserId = @userId; DELETE FROM Users WHERE Id = @userId;",
                new { userId, id = userId.ToString() });
            _factory.Services.GetRequiredService<SignInThrottle>().Clear(email);
        }
    }
}
