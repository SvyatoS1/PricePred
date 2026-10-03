using PricePred.Domain.Enums;

namespace PricePred.Application.Common.Interfaces;

public sealed record AuthenticatedUser(Guid Id, string Email, UserRole Role);

public interface IUserAuthenticator
{
    /// <summary>Returns the user when the credentials are valid, otherwise null (never says which part was wrong).</summary>
    Task<AuthenticatedUser?> ValidateCredentialsAsync(string email, string password, CancellationToken ct = default);

    /// <summary>True while the user still exists with the same role (used to end sessions of removed or demoted users).</summary>
    Task<bool> IsStillValidAsync(Guid userId, UserRole role, CancellationToken ct = default);
}
