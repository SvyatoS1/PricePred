using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PricePred.Application.Administration;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Persistence;

namespace PricePred.Infrastructure.Identity;

/// <summary>Bound from the "Auth" configuration section.</summary>
public sealed class LoginLockoutOptions
{
    /// <summary>Wrong passwords in a row that lock the account.</summary>
    public int MaxFailedLogins { get; set; } = 5;

    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);

    public void Validate()
    {
        if (MaxFailedLogins < 1) throw new InvalidOperationException("Auth:MaxFailedLogins must be at least 1.");
        if (LockoutDuration <= TimeSpan.Zero) throw new InvalidOperationException("Auth:LockoutDuration must be positive.");
    }
}

/// <summary>Checks credentials against the Users table with the framework's PBKDF2 password hasher, with account lockout.</summary>
internal sealed class UserAuthenticator(AppDbContext db, LoginLockoutOptions lockout, TimeProvider time) : IUserAuthenticator
{
    private static readonly PasswordHasher<User> Hasher = new();

    // Verified against when the email is unknown, so a miss costs the same as a wrong password (no user enumeration by timing).
    private static readonly string DummyHash = Hasher.HashPassword(new User(), Guid.NewGuid().ToString("N"));

    public async Task<LoginResult> ValidateCredentialsAsync(string email, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password)) return LoginResult.Invalid;

        var normalized = ManageUsersUseCase.NormalizeEmail(email);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == normalized, ct);
        var now = time.GetUtcNow().UtcDateTime;

        // While locked the password is not even checked: a right guess must not be confirmed, nor reset the lock.
        if (user?.LockoutEndsAt is { } lockedUntil && lockedUntil > now) return LoginResult.Locked(lockedUntil);

        var verified = Hasher.VerifyHashedPassword(user ?? new User(), user?.PasswordHash ?? DummyHash, password);
        if (user is null) return LoginResult.Invalid;
        if (!user.IsActive) return LoginResult.Invalid;   // after the hash, so a deactivated account costs the same as any other
        if (verified == PasswordVerificationResult.Failed)
        {
            var until = await RecordFailureAsync(user.Id, now, ct);
            return until is { } locked ? LoginResult.Locked(locked) : LoginResult.Invalid;
        }

        await ClearFailuresAsync(user, ct);
        return LoginResult.Success(new AuthenticatedUser(user.Id, user.Email, user.Role, user.SecurityStamp));
    }

    public Task<bool> IsStillValidAsync(Guid userId, Domain.Enums.UserRole role, Guid securityStamp, CancellationToken ct = default) =>
        db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsActive && u.Role == role && u.SecurityStamp == securityStamp, ct);

    public async Task<ChangePasswordResult> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct);
        if (user is null) return new ChangePasswordResult(ChangePasswordOutcome.NotFound);

        var now = time.GetUtcNow().UtcDateTime;
        if (user.LockoutEndsAt is { } lockedUntil && lockedUntil > now)
            return new ChangePasswordResult(ChangePasswordOutcome.LockedOut, LockedUntil: lockedUntil);

        // A stolen session must not become a free password-guessing oracle: wrong attempts count here as well.
        if (Hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword ?? string.Empty) == PasswordVerificationResult.Failed)
        {
            var until = await RecordFailureAsync(userId, now, ct);
            return until is { } locked
                ? new ChangePasswordResult(ChangePasswordOutcome.LockedOut, LockedUntil: locked)
                : new ChangePasswordResult(ChangePasswordOutcome.WrongCurrentPassword);
        }

        var stamp = Guid.NewGuid();
        var hash = Hash(newPassword);
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.PasswordHash, hash)
            .SetProperty(u => u.SecurityStamp, stamp)
            .SetProperty(u => u.FailedLoginCount, 0)
            .SetProperty(u => u.LockoutEndsAt, (DateTime?)null), ct);
        return new ChangePasswordResult(ChangePasswordOutcome.Changed, new AuthenticatedUser(user.Id, user.Email, user.Role, stamp));
    }

    /// <summary>
    /// Counts the failure in one statement (parallel guesses cannot slip under the limit) and, on the last allowed one, locks
    /// the account and starts counting again from zero.
    /// </summary>
    /// <returns>When the account is locked until, or null while it is not locked.</returns>
    private async Task<DateTime?> RecordFailureAsync(Guid userId, DateTime now, CancellationToken ct)
    {
        var max = lockout.MaxFailedLogins;
        var until = now + lockout.LockoutDuration;
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.LockoutEndsAt, u => u.FailedLoginCount + 1 >= max ? (DateTime?)until : u.LockoutEndsAt)
            .SetProperty(u => u.FailedLoginCount, u => u.FailedLoginCount + 1 >= max ? 0 : u.FailedLoginCount + 1), ct);

        var lockedUntil = await db.Users.Where(u => u.Id == userId).Select(u => u.LockoutEndsAt).FirstAsync(ct);
        return lockedUntil > now ? lockedUntil : null;
    }

    private async Task ClearFailuresAsync(User user, CancellationToken ct)
    {
        if (user.FailedLoginCount == 0 && user.LockoutEndsAt is null) return;
        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.FailedLoginCount, 0)
            .SetProperty(u => u.LockoutEndsAt, (DateTime?)null), ct);
    }

    public static string Hash(string password) => Hasher.HashPassword(new User(), password);
}
