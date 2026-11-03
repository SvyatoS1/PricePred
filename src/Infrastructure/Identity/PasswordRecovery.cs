using Microsoft.EntityFrameworkCore;
using PricePred.Application.Administration;
using PricePred.Infrastructure.Persistence;

namespace PricePred.Infrastructure.Identity;

/// <summary>
/// The way back in when nobody can sign in: administrators cannot reset their own password in the app, so a lone administrator who
/// forgot it would otherwise be locked out for good. Command line only (<c>--reset-password</c>): whoever can run it already
/// holds the database credentials, so it grants nothing they did not have.
/// </summary>
public static class PasswordRecovery
{
    /// <summary>Replaces the password, clears any lockout and ends the user's sessions, as an administrator's reset does.</summary>
    /// <returns>The new temporary password, or null when no user has that email.</returns>
    public static async Task<string?> ResetAsync(AppDbContext db, string? email, CancellationToken ct = default)
    {
        var normalized = ManageUsersUseCase.NormalizeEmail(email);
        var password = TemporaryPassword.Generate();
        var hash = UserAuthenticator.Hash(password);
        var stamp = Guid.NewGuid();

        var updated = await db.Users.Where(u => u.Email == normalized).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.PasswordHash, hash)
            .SetProperty(u => u.SecurityStamp, stamp)
            .SetProperty(u => u.FailedLoginCount, 0)
            .SetProperty(u => u.LockoutEndsAt, (DateTime?)null), ct);
        return updated == 1 ? password : null;
    }
}
