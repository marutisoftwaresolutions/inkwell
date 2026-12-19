using System.Net;
using System.Security.Cryptography;
using System.Text;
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
/// Accounts created before 1.1.1 hold a 100,000-iteration hash. Signing in through the Desk form replaces
/// it with the current format, and the password keeps working afterwards; nobody has to reset anything.
/// </summary>
public class PasswordUpgradeTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Token = "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"";
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public PasswordUpgradeTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    private static string LegacyHash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    [Fact]
    public async Task Signing_in_upgrades_a_legacy_hash_and_the_password_still_works()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;

        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var email = $"zz-hash-{Guid.NewGuid():N}"[..20] + "@example.invalid";
        const string password = "Legacy-Pass-1";
        var legacy = LegacyHash(password);
        var userId = await users.CreateAsync(new User { Email = email, Username = email, DisplayName = "Hash upgrade", PasswordHash = legacy, Role = "Author", IsActive = true });

        await using var conn = new SqlConnection(cs);
        try
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            var page = await (await client.GetAsync("/account/login")).Content.ReadAsStringAsync();
            var signedIn = await client.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = Regex.Match(page, Token).Groups[1].Value, ["email"] = email, ["password"] = password,
            }));
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);

            var stored = await conn.ExecuteScalarAsync<string>("SELECT PasswordHash FROM Users WHERE Id = @userId", new { userId });
            Assert.NotEqual(legacy, stored);
            Assert.StartsWith($"pbkdf2${PasswordHasher.Iterations}$", stored);
            Assert.True(PasswordHasher.Verify(password, stored));

            // The API path (AuthService) sees the upgraded hash and accepts the same password.
            var auth = scope.ServiceProvider.GetRequiredService<AuthService>();
            var (user, error) = await auth.ValidateLoginAsync(email, password);
            Assert.Null(error);
            Assert.NotNull(user);
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM AuditLogs WHERE EntityId = @id OR UserId = @userId; DELETE FROM Users WHERE Id = @userId;",
                new { userId, id = userId.ToString() });
            _factory.Services.GetRequiredService<SignInThrottle>().Clear(email);
        }
    }
}
