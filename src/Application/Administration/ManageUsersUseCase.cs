using System.Net.Mail;
using System.Security.Cryptography;
using PricePred.Domain.Enums;

namespace PricePred.Application.Administration;

public sealed record UserListItem(Guid Id, string Email, UserRole Role, bool IsActive, DateTime? LockoutEndsAt);

public enum UserChangeResult
{
    Applied,
    NotFound,

    /// <summary>The change would leave no active administrator; nothing changed.</summary>
    LastAdministrator,
}

/// <summary>
/// The Users table for administration. The actorId arguments name who is acting, for the operations log.
/// The last-administrator rule is enforced here, under a lock, because only the database can decide it safely when two
/// administrators act at once.
/// </summary>
public interface IUserDirectory
{
    /// <summary>All users, by email.</summary>
    Task<IReadOnlyList<UserListItem>> ListAsync(CancellationToken ct = default);

    /// <returns>The new user's id, or null when the email is already taken.</returns>
    Task<Guid?> TryCreateAsync(string email, UserRole role, string password, Guid actorId, CancellationToken ct = default);

    Task<UserChangeResult> ChangeRoleAsync(Guid userId, UserRole role, Guid actorId, CancellationToken ct = default);

    Task<UserChangeResult> SetActiveAsync(Guid userId, bool isActive, Guid actorId, CancellationToken ct = default);

    /// <summary>Replaces the password, clears any lockout and ends the user's sessions.</summary>
    Task<UserChangeResult> ResetPasswordAsync(Guid userId, string password, Guid actorId, CancellationToken ct = default);

    Task<UserChangeResult> UnlockAsync(Guid userId, Guid actorId, CancellationToken ct = default);
}

public enum CreateUserOutcome
{
    Created,
    InvalidEmail,
    EmailTaken,
}

public sealed record CreateUserResult(CreateUserOutcome Outcome, Guid? UserId = null, string? TemporaryPassword = null);

public enum ManageUserOutcome
{
    Applied,
    NotFound,

    /// <summary>Administrators cannot demote, deactivate or reset themselves: that is how a system loses its last way in by accident.</summary>
    OwnAccount,
    LastAdministrator,
}

public sealed record ResetPasswordResult(ManageUserOutcome Outcome, string? TemporaryPassword = null);

/// <summary>
/// User administration. New and reset passwords are generated here and shown once: administrators never choose or keep
/// people's passwords, and users replace them through "change password".
/// </summary>
public sealed class ManageUsersUseCase(IUserDirectory users)
{
    public const int MaxEmailLength = 320;

    public async Task<CreateUserResult> CreateAsync(string email, UserRole role, Guid actorId, CancellationToken ct = default)
    {
        var normalized = NormalizeEmail(email);
        if (!IsValidEmail(normalized)) return new CreateUserResult(CreateUserOutcome.InvalidEmail);

        var password = TemporaryPassword.Generate();
        var id = await users.TryCreateAsync(normalized, role, password, actorId, ct);
        return id is { } created
            ? new CreateUserResult(CreateUserOutcome.Created, created, password)
            : new CreateUserResult(CreateUserOutcome.EmailTaken);
    }

    public async Task<ManageUserOutcome> ChangeRoleAsync(Guid userId, UserRole role, Guid actorId, CancellationToken ct = default) =>
        userId == actorId ? ManageUserOutcome.OwnAccount : Map(await users.ChangeRoleAsync(userId, role, actorId, ct));

    public async Task<ManageUserOutcome> SetActiveAsync(Guid userId, bool isActive, Guid actorId, CancellationToken ct = default) =>
        userId == actorId ? ManageUserOutcome.OwnAccount : Map(await users.SetActiveAsync(userId, isActive, actorId, ct));

    public async Task<ResetPasswordResult> ResetPasswordAsync(Guid userId, Guid actorId, CancellationToken ct = default)
    {
        if (userId == actorId) return new ResetPasswordResult(ManageUserOutcome.OwnAccount);

        var password = TemporaryPassword.Generate();
        var outcome = Map(await users.ResetPasswordAsync(userId, password, actorId, ct));
        return new ResetPasswordResult(outcome, outcome == ManageUserOutcome.Applied ? password : null);
    }

    public async Task<ManageUserOutcome> UnlockAsync(Guid userId, Guid actorId, CancellationToken ct = default) =>
        Map(await users.UnlockAsync(userId, actorId, ct));

    /// <summary>Emails are compared in this form everywhere, so one person cannot have two accounts by capitalisation.</summary>
    public static string NormalizeEmail(string? email) => (email ?? string.Empty).Trim().ToLowerInvariant();

    internal static bool IsValidEmail(string normalized) =>
        normalized.Length <= MaxEmailLength
        && MailAddress.TryCreate(normalized, out var parsed)
        && parsed.Address == normalized      // rejects "Name <a@b>" and the like
        && parsed.Host.Contains('.');

    private static ManageUserOutcome Map(UserChangeResult result) => result switch
    {
        UserChangeResult.Applied => ManageUserOutcome.Applied,
        UserChangeResult.LastAdministrator => ManageUserOutcome.LastAdministrator,
        _ => ManageUserOutcome.NotFound,
    };
}

public static class TemporaryPassword
{
    // No look-alikes (0/O, 1/l/I): it may be read out or typed from a screen.
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public const int Length = 16;

    public static string Generate() => RandomNumberGenerator.GetString(Alphabet, Length);
}
