using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Enums;

namespace PricePred.Web.Auth;

/// <summary>
/// A Blazor Server circuit outlives the request that authenticated it, so by default a signed-in user keeps working after
/// they are removed or demoted. This re-checks the user against the database every few minutes and ends the session
/// (the next navigation goes to the login page) when they no longer exist with the same role.
/// </summary>
internal sealed class RevalidatingAuthenticationStateProvider(ILoggerFactory loggerFactory, IServiceScopeFactory scopes)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval { get; } = TimeSpan.FromMinutes(5);

    protected override Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken) =>
        IsStillValidAsync(authenticationState.User, cancellationToken);

    internal async Task<bool> IsStillValidAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        if (user.Identity?.IsAuthenticated != true) return true;   // nothing to revoke; authorization attributes still apply

        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            || !Enum.TryParse<UserRole>(user.FindFirstValue(ClaimTypes.Role), out var role))
            return false;                                          // a principal without our claims is not ours

        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IUserAuthenticator>().IsStillValidAsync(id, role, ct);
    }
}
