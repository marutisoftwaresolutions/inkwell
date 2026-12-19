using Blog.Core.Domain;
using Blog.Core.Interfaces;

namespace Blog.Core.Services;

public class AuthService
{
    private readonly IUserRepository _users;

    public AuthService(IUserRepository users)
    {
        _users = users;
    }

    public string HashPassword(string password) => PasswordHasher.Hash(password);

    public bool VerifyPassword(string password, string hash) => PasswordHasher.Verify(password, hash);

    public async Task<(User? user, string? error)> ValidateLoginAsync(string email, string password)
    {
        var user = await _users.GetByEmailAsync(email);
        // Same work and the same answer whether or not the address has an account; whether an account is
        // disabled is said only to someone who has just given its correct password.
        if (!PasswordHasher.VerifyOrSpendEqualTime(password, user?.PasswordHash ?? (user is null ? null : "")))
            return (null, "Invalid email or password.");
        if (!user!.IsActive) return (null, "Account is disabled.");

        await UpgradeHashAsync(user, password);

        return (user, null);
    }


    /// <summary>
    /// After a correct password: replace a hash written in the older, weaker format. Fails soft: a
    /// sign-in never fails because the upgrade could not be saved; it is simply tried again next time.
    /// </summary>
    public async Task UpgradeHashAsync(User user, string password)
    {
        if (!PasswordHasher.NeedsRehash(user.PasswordHash)) return;
        try
        {
            var upgraded = PasswordHasher.Hash(password);
            await _users.UpdatePasswordHashAsync(user.Id, upgraded);
            user.PasswordHash = upgraded;
        }
        catch { /* fail open: the old hash still verifies */ }
    }
}
