using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using PricePred.Application.Administration;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Persistence;

namespace PricePred.Infrastructure.Identity;

internal sealed class UserDirectory(AppDbContext db, ILogger<UserDirectory> logger) : IUserDirectory
{
    /// <summary>Serializes changes that could remove an administrator: two administrators demoting each other must not both win.</summary>
    private const long AdministratorsLockKey = 7_240_002;

    public async Task<IReadOnlyList<UserListItem>> ListAsync(CancellationToken ct = default) =>
        await db.Users.AsNoTracking()
            .OrderBy(u => u.Email)
            .Select(u => new UserListItem(u.Id, u.Email, u.Role, u.IsActive, u.LockoutEndsAt))
            .ToListAsync(ct);

    public async Task<Guid?> TryCreateAsync(string email, UserRole role, string password, Guid actorId, CancellationToken ct = default)
    {
        var user = new User { Id = Guid.NewGuid(), Email = email, Role = role, PasswordHash = UserAuthenticator.Hash(password) };
        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return null;   // the unique index decides, so two administrators adding the same person cannot both succeed
        }
        finally
        {
            db.Entry(user).State = EntityState.Detached;
        }

        logger.LogInformation("User {UserId} ({Role}) created by {ActorId}", user.Id, role, actorId);
        return user.Id;
    }

    public Task<UserChangeResult> ChangeRoleAsync(Guid userId, UserRole role, Guid actorId, CancellationToken ct = default) =>
        ChangeAdministratorRelevantAsync(userId, u => u.Role = role, actorId, $"role set to {role}", ct);

    public Task<UserChangeResult> SetActiveAsync(Guid userId, bool isActive, Guid actorId, CancellationToken ct = default) =>
        ChangeAdministratorRelevantAsync(userId, u => u.IsActive = isActive, actorId, isActive ? "activated" : "deactivated", ct);

    public async Task<UserChangeResult> ResetPasswordAsync(Guid userId, string password, Guid actorId, CancellationToken ct = default)
    {
        var hash = UserAuthenticator.Hash(password);
        var stamp = Guid.NewGuid();
        var updated = await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.PasswordHash, hash)
            .SetProperty(u => u.SecurityStamp, stamp)
            .SetProperty(u => u.FailedLoginCount, 0)
            .SetProperty(u => u.LockoutEndsAt, (DateTime?)null), ct);
        if (updated == 0) return UserChangeResult.NotFound;

        logger.LogInformation("Password of user {UserId} reset by {ActorId}", userId, actorId);
        return UserChangeResult.Applied;
    }

    public async Task<UserChangeResult> UnlockAsync(Guid userId, Guid actorId, CancellationToken ct = default)
    {
        var updated = await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.FailedLoginCount, 0)
            .SetProperty(u => u.LockoutEndsAt, (DateTime?)null), ct);
        if (updated == 0) return UserChangeResult.NotFound;

        logger.LogInformation("User {UserId} unlocked by {ActorId}", userId, actorId);
        return UserChangeResult.Applied;
    }

    private async Task<UserChangeResult> ChangeAdministratorRelevantAsync(
        Guid userId, Action<User> change, Guid actorId, string description, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({AdministratorsLockKey})", ct);

            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is null) return UserChangeResult.NotFound;

            var wasActiveAdministrator = IsActiveAdministrator(user);
            change(user);
            if (wasActiveAdministrator && !IsActiveAdministrator(user)
                && !await db.Users.AnyAsync(u => u.Id != userId && u.IsActive && u.Role == UserRole.Administrator, ct))
            {
                return UserChangeResult.LastAdministrator;
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            logger.LogInformation("User {UserId} {Change} by {ActorId}", userId, description, actorId);
            return UserChangeResult.Applied;
        }
        finally
        {
            db.ChangeTracker.Clear();   // this method owns the one entity it loaded; a refused change must not linger as modified
        }
    }

    private static bool IsActiveAdministrator(User user) => user.IsActive && user.Role == UserRole.Administrator;
}
