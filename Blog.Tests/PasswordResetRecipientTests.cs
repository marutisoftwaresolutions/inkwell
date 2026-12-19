using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Blog.Core.Interfaces;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// A reset link is mailed to the address stored on the account, never to the text typed into the form.
/// The account lookup compares under the database collation, where "straße" equals "strasse"; before
/// this was fixed, typing a look-alike of a real account's address sent that account's link to the
/// look-alike. The newsletter's "join again" mail had the same shape and is held to the same rule.
/// </summary>
public class PasswordResetRecipientTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public PasswordResetRecipientTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    private sealed class RecordingEmail : IEmailService
    {
        public ConcurrentQueue<(string To, string Body)> Sent { get; } = new();
        public bool IsConfigured => true;
        public Task SendAsync(string toEmail, string toName, string subject, string htmlBody)
        {
            Sent.Enqueue((toEmail, htmlBody));
            return Task.CompletedTask;
        }
        public Task<EmailSendResult> SendMessageAsync(EmailMessage message, CancellationToken ct = default)
        {
            Sent.Enqueue((message.ToEmail, message.Html));
            return Task.FromResult(EmailSendResult.Ok);
        }
    }

    [Fact]
    public async Task A_look_alike_address_never_receives_another_accounts_reset_link()
    {
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection") ?? "";
        try
        {
            using var probe = new SqlConnection(new SqlConnectionStringBuilder(cs) { ConnectTimeout = 3 }.ConnectionString);
            probe.Open();
        }
        catch (Exception ex) { _out.WriteLine("Dev database unavailable — skipping. " + ex.Message); return; }

        var mail = new RecordingEmail();
        var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IEmailService>();
            s.AddSingleton<IEmailService>(mail);
        }));

        var userId = Guid.NewGuid();
        var stored = $"reset-strasse-{userId:N}@example.invalid";
        var lookAlike = $"reset-straße-{userId:N}@example.invalid";

        await using var conn = new SqlConnection(cs);
        try
        {
            await conn.ExecuteAsync(@"INSERT INTO Users (Id, Email, Username, DisplayName, PasswordHash, Role, IsActive, UpdatedAt)
                                      VALUES (@userId, @stored, @stored, N'Reset check', N'x', 'Author', 1, SYSUTCDATETIME())", new { userId, stored });
            // Whether this server's collation treats the two as one address. On the default collation it does.
            var collides = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Users WHERE Email = @lookAlike", new { lookAlike }) > 0;
            _out.WriteLine($"Collation treats the look-alike as the stored address: {collides}");

            var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var form = await (await client.GetAsync("/account/forgot-password")).Content.ReadAsStringAsync();
            var token = Regex.Match(form, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
            Assert.False(string.IsNullOrEmpty(token), "The forgot-password form should render when mail is configured.");

            var response = await client.PostAsync("/account/forgot-password", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["email"] = lookAlike,
            }));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            Assert.DoesNotContain(mail.Sent, m => m.To == lookAlike);
            Assert.DoesNotContain(mail.Sent, m => m.Body.Contains("straße", StringComparison.Ordinal));
            if (collides)
            {
                var sent = Assert.Single(mail.Sent);
                Assert.Equal(stored, sent.To);
                Assert.Contains("/account/reset-password?token=", sent.Body);
            }
            else
            {
                Assert.Empty(mail.Sent);
            }
        }
        finally
        {
            await conn.ExecuteAsync(@"DELETE FROM AuditLogs WHERE EntityType = 'Auth' AND EntityId = @id;
                                      DELETE FROM Users WHERE Id = @userId", new { id = userId.ToString(), userId });
        }
    }

    [Fact]
    public void No_account_mail_is_addressed_from_the_typed_form_value()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DBScripts", "init.sql"))) dir = dir.Parent;
        var controllers = Path.Combine(dir!.FullName, "Blog.Web", "Controllers");

        var account = File.ReadAllText(Path.Combine(controllers, "AccountController.cs"));
        Assert.DoesNotContain("_email.SendAsync(email", account);
        Assert.Contains("var to = user.Email;", account);
        Assert.Contains("_email.SendAsync(to,", account);

        // The newsletter may mail the typed address only when it has just stored that exact text as a new
        // member; a mail about an existing member goes to the member's stored address.
        var newsletter = File.ReadAllText(Path.Combine(controllers, "NewsletterController.cs"));
        Assert.Contains("_email.SendAsync(existing.Email,", newsletter);
        Assert.Single(Regex.Matches(newsletter, @"_email\.SendAsync\(email,"));
    }
}
