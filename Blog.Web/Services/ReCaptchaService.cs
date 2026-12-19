using System.Text.Json.Serialization;

namespace Blog.Web.Services;

/// <summary>
/// Checks a reCAPTCHA token with Google for the comment and newsletter forms.
/// <para>
/// Google is called with a five-second timeout. When it cannot be reached or answers with something that
/// is not a verdict, the outcome follows <c>ReCaptcha:WhenUnavailable</c>: <c>Allow</c> (the default, the
/// project's fail-open stance for optional checks; comment moderation and the spam filter still apply) or
/// <c>Refuse</c> (the form asks the reader to try again). A token Google actually rejects is always refused.
/// Before this, an unreachable Google turned the form post into a 500.
/// </para>
/// </summary>
public class ReCaptchaService
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly string _secretKey;
    private readonly bool _allowWhenUnavailable;
    private readonly ILogger<ReCaptchaService>? _log;

    public ReCaptchaService(HttpClient http, IConfiguration config, ILogger<ReCaptchaService>? log = null)
    {
        _http = http;
        _http.Timeout = Timeout;
        _secretKey = config["ReCaptcha:SecretKey"] ?? string.Empty;
        _allowWhenUnavailable = !string.Equals(config["ReCaptcha:WhenUnavailable"], "Refuse", StringComparison.OrdinalIgnoreCase);
        _log = log;
    }

    public async Task<bool> ValidateAsync(string? token)
    {
        // If not configured, skip validation (safe default for development)
        if (string.IsNullOrWhiteSpace(_secretKey))
            return true;

        if (string.IsNullOrWhiteSpace(token))
            return false;

        try
        {
            using var response = await _http.PostAsync(
                "https://www.google.com/recaptcha/api/siteverify",
                new FormUrlEncodedContent([
                    new KeyValuePair<string, string>("secret", _secretKey),
                    new KeyValuePair<string, string>("response", token)
                ]));
            if (!response.IsSuccessStatusCode)
                return Unavailable($"HTTP {(int)response.StatusCode}");

            var result = await response.Content.ReadFromJsonAsync<ReCaptchaResult>();
            return result is null ? Unavailable("empty answer") : result.Success;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException)
        {
            return Unavailable(ex.GetType().Name);
        }
    }

    private bool Unavailable(string why)
    {
        _log?.LogWarning("reCAPTCHA check could not be completed ({Reason}); {Outcome} by ReCaptcha:WhenUnavailable.",
            why, _allowWhenUnavailable ? "allowed" : "refused");
        return _allowWhenUnavailable;
    }
}

file sealed class ReCaptchaResult
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("error-codes")]
    public string[]? ErrorCodes { get; set; }
}
