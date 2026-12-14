using PricePred.Application.Administration;
using PricePred.Domain.Enums;

namespace PricePred.Application.Common.Interfaces;

/// <param name="SecurityStamp">Goes into the session: the session is valid only while it matches the user's current stamp.</param>
public sealed record AuthenticatedUser(Guid Id, string Email, UserRole Role, Guid SecurityStamp);

public enum LoginOutcome
{
    Succeeded,

    /// <summary>Unknown email, wrong password or a deactivated account: deliberately not told apart.</summary>
    InvalidCredentials,

    /// <summary>Too many wrong passwords in a row: refused until <see cref="LoginResult.LockedUntil"/>, whatever the password.</summary>
    LockedOut,
}

public sealed record LoginResult(LoginOutcome Outcome, AuthenticatedUser? User = null, DateTime? LockedUntil = null)
{
    public static readonly LoginResult Invalid = new(LoginOutcome.InvalidCredentials);

    public static LoginResult Success(AuthenticatedUser user) => new(LoginOutcome.Succeeded, user);

    public static LoginResult Locked(DateTime until) => new(LoginOutcome.LockedOut, LockedUntil: until);
}

public interface IUserAuthenticator
{
    /// <summary>
    /// Checks the credentials. Never says which part was wrong. After too many wrong passwords in a row the account is locked
    /// for a while (the per-address rate limit alone does not stop a slow guesser spread over many addresses).
    /// </summary>
    Task<LoginResult> ValidateCredentialsAsync(string email, string password, CancellationToken ct = default);

    /// <summary>
    /// True while the session's user still exists, is active, has the same role and the same security stamp. Checked on every
    /// request and periodically for open dashboards, so deactivating a user or resetting a password takes effect immediately.
    /// </summary>
    Task<bool> IsStillValidAsync(Guid userId, UserRole role, Guid securityStamp, CancellationToken ct = default);

    /// <summary>
    /// Replaces the password after checking the current one (wrong attempts count towards the account lockout). Ends the user's
    /// other sessions: the result carries the new stamp for the caller's own.
    /// </summary>
    Task<ChangePasswordResult> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, CancellationToken ct = default);
}
