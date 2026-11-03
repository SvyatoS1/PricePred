using PricePred.Application.Common.Interfaces;

namespace PricePred.Application.Administration;

public enum ChangePasswordOutcome
{
    Changed,
    WrongCurrentPassword,

    /// <summary>Too many wrong passwords in a row: the same account lockout as at sign-in.</summary>
    LockedOut,
    TooShort,
    TooLong,

    /// <summary>The new password is the current one, or the account's email.</summary>
    TooObvious,
    NotFound,
}

/// <param name="User">The user with their new security stamp: older sessions have ended, this one needs a fresh cookie.</param>
public sealed record ChangePasswordResult(ChangePasswordOutcome Outcome, AuthenticatedUser? User = null, DateTime? LockedUntil = null);

/// <summary>A signed-in user replaces their own password (typically the temporary one an administrator handed them).</summary>
public sealed class ChangeOwnPasswordUseCase(IUserAuthenticator authenticator)
{
    public const int MinLength = 12;

    /// <summary>Hashing cost grows with input; nobody needs a longer password than this.</summary>
    public const int MaxLength = 200;

    public async Task<ChangePasswordResult> ExecuteAsync(
        Guid userId, string email, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < MinLength) return new ChangePasswordResult(ChangePasswordOutcome.TooShort);
        if (newPassword.Length > MaxLength) return new ChangePasswordResult(ChangePasswordOutcome.TooLong);
        if (newPassword == currentPassword || string.Equals(newPassword, email, StringComparison.OrdinalIgnoreCase))
            return new ChangePasswordResult(ChangePasswordOutcome.TooObvious);

        return await authenticator.ChangePasswordAsync(userId, currentPassword, newPassword, ct);
    }
}
