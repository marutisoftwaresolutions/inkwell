using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Dapper;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Blog.Infrastructure.Data.Repositories;

public class SettingRepository : ISettingRepository
{
    private readonly DapperContext _ctx;
    private readonly ILogger<SettingRepository> _log;

    public SettingRepository(DapperContext ctx, ILogger<SettingRepository> log)
    {
        _ctx = ctx;
        _log = log;
    }

    // Per-request memo. Repositories are registered per request (scoped), so this never outlives one request or crosses
    // users. A public page asked for the site settings seven times several times (the controller, the layout, the navbar and the footer
    // each did); now the first asks the database and the rest reuse it. Any write through this repository clears it.
    // The stored text is kept, not the object: every caller gets its own copy, so one that changes a value without
    // saving it cannot change what the next caller sees.
    private readonly Dictionary<Guid, string?> _json = new();

    public async Task<UserSettings> GetSettingsAsync(Guid userId)
    {
        if (!_json.TryGetValue(userId, out var json))
        {
            using var conn = _ctx.CreateConnection();
            json = await conn.ExecuteScalarAsync<string>(
                "SELECT JsonPayload FROM Settings WHERE UserId = @UserId",
                new { UserId = userId });
            _json[userId] = json;
        }

        if (string.IsNullOrEmpty(json))
        {
            // If they have no settings row yet, return defaults
            return new UserSettings { UserId = userId };
        }

        try
        {
            var settings = JsonSerializer.Deserialize<UserSettings>(json) ?? new UserSettings();
            settings.UserId = userId; // Ensure ID matches perfectly
            return settings;
        }
        catch (JsonException ex)
        {
            // The page still renders on defaults (fail open), but this is never silent: the next save from the
            // Settings screen would replace the stored values with those defaults, so the operator must know.
            _log.LogError(ex, "Settings for {UserId} could not be read (stored JSON is not valid: {Reason}); defaults are in use until it is fixed. Saving Settings now would overwrite the stored values.", userId, ex.Message);
            return new UserSettings { UserId = userId };
        }
    }

    public async Task SaveSettingsAsync(Guid userId, UserSettings settings)
    {
        settings.UserId = userId; // Force sync
        var json = JsonSerializer.Serialize(settings);

        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync(@"
            MERGE Settings AS target
            USING (SELECT @UserId AS UserId, @JsonPayload AS JsonPayload, SYSUTCDATETIME() AS UpdatedAt) AS source
            ON target.UserId = source.UserId
            WHEN MATCHED THEN
                UPDATE SET JsonPayload = source.JsonPayload, UpdatedAt = source.UpdatedAt
            WHEN NOT MATCHED THEN
                INSERT (UserId, JsonPayload, UpdatedAt) VALUES (source.UserId, source.JsonPayload, source.UpdatedAt);",
            new { UserId = userId, JsonPayload = json });
        _json[userId] = json;
    }

    public async Task<bool> IsInstalledAsync()
    {
        using var conn = _ctx.CreateConnection();
        // Just verify if any settings row exists, implying installation
        var count = await conn.ExecuteScalarAsync<int>("SELECT COUNT(1) FROM Settings");
        return count > 0;
    }

    public async Task DismissOnboardingAsync(Guid userId)
    {
        var settings = await GetSettingsAsync(userId);
        settings.OnboardingDismissed = true;
        await SaveSettingsAsync(userId, settings);
    }

    public async Task CompleteOnboardingTaskAsync(Guid userId, string taskId)
    {
        var settings = await GetSettingsAsync(userId);
        if (!settings.OnboardingCompletedTasks.Contains(taskId))
        {
            settings.OnboardingCompletedTasks.Add(taskId);
            await SaveSettingsAsync(userId, settings);
        }
    }

}
