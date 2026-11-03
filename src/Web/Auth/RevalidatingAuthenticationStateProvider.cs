using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using PricePred.Application.Common.Interfaces;

namespace PricePred.Web.Auth;

/// <summary>
/// A Blazor Server circuit outlives the request that authenticated it, so by default a signed-in user keeps working after
/// they are deactivated or demoted. This re-checks the user against the database every minute and ends the session
/// (the next navigation goes to the login page) when it is no longer valid. HTTP requests are checked on every request.
/// </summary>
internal sealed class RevalidatingAuthenticationStateProvider(ILoggerFactory loggerFactory, IServiceScopeFactory scopes)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval { get; } = TimeSpan.FromMinutes(1);

    protected override Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken) =>
        IsStillValidAsync(authenticationState.User, cancellationToken);

    internal async Task<bool> IsStillValidAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        if (user.Identity?.IsAuthenticated != true) return true;   // nothing to revoke; authorization attributes still apply

        await using var scope = scopes.CreateAsyncScope();
        return await AuthPrincipal.IsCurrentAsync(user, scope.ServiceProvider.GetRequiredService<IUserAuthenticator>(), ct);
    }
}
