using Blog.Core.Domain;

namespace Blog.Core.Interfaces;

public interface ISettingRepository
{
    Task<UserSettings> GetSettingsAsync(Guid userId);
    Task SaveSettingsAsync(Guid userId, UserSettings settings);
    Task DismissOnboardingAsync(Guid userId);
    Task CompleteOnboardingTaskAsync(Guid userId, string taskId);
    
    // True once the first-run wizard has stored its marker; read by the setup guard and first-run redirect.
    Task<bool> IsInstalledAsync();
}
