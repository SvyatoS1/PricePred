using System.Security.Claims;
using Hangfire;
using Microsoft.AspNetCore.Components.Authorization;
using PricePred.Application.Administration;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Recommendations;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;
using PricePred.Infrastructure.Jobs;
using PricePred.Web.Auth;

namespace PricePred.Web.Dashboard;

internal sealed class AdminService(IServiceScopeFactory scopes, AuthenticationStateProvider auth) : IAdminService
{
    public Task<PagedResult<ProductListItem>> GetProductsAsync(ProductListQuery query, CancellationToken ct = default) =>
        AsAdministratorAsync((sp, _) => sp.GetRequiredService<IProductAdminQueries>().GetProductsAsync(query, ct), ct);

    public Task<IReadOnlyList<string>> GetProductCategoriesAsync(CancellationToken ct = default) =>
        AsAdministratorAsync((sp, _) => sp.GetRequiredService<IProductAdminQueries>().GetCategoriesAsync(ct), ct);

    public Task<ProductListItem?> GetProductAsync(Guid productId, CancellationToken ct = default) =>
        AsAdministratorAsync((sp, _) => sp.GetRequiredService<IProductAdminQueries>().GetProductAsync(productId, ct), ct);

    public Task<UpdateProductRulesResult> SaveRulesAsync(
        Guid productId, ProductRules rules, int expectedRulesVersion, bool confirmInfeasible, CancellationToken ct = default) =>
        AsAdministratorAsync((sp, actor) => sp.GetRequiredService<UpdateProductRulesUseCase>()
            .ExecuteAsync(new UpdateProductRulesCommand(productId, rules, expectedRulesVersion, confirmInfeasible, actor), ct), ct);

    public Task<bool> QueueRecalculationAsync(CancellationToken ct = default) =>
        AsAdministratorAsync((sp, _) =>
        {
            if (sp.GetService<IBackgroundJobClient>() is not { } jobs) return Task.FromResult(false);
            jobs.Enqueue<PriceRecalculationJob>(j => j.RunAsync(CancellationToken.None));
            return Task.FromResult(true);
        }, ct);

    public Task<IReadOnlyList<UserListItem>> GetUsersAsync(CancellationToken ct = default) =>
        AsAdministratorAsync((sp, _) => sp.GetRequiredService<IUserDirectory>().ListAsync(ct), ct);

    public async Task<Guid?> GetCurrentUserIdAsync()
    {
        var state = await auth.GetAuthenticationStateAsync();
        return Guid.TryParse(state.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
    }

    public Task<CreateUserResult> CreateUserAsync(string email, UserRole role, CancellationToken ct = default) =>
        AsAdministratorAsync((sp, actor) => sp.GetRequiredService<ManageUsersUseCase>().CreateAsync(email, role, actor, ct), ct);

    public Task<ManageUserOutcome> ChangeRoleAsync(Guid userId, UserRole role, CancellationToken ct = default) =>
        AsAdministratorAsync((sp, actor) => sp.GetRequiredService<ManageUsersUseCase>().ChangeRoleAsync(userId, role, actor, ct), ct);

    public Task<ManageUserOutcome> SetActiveAsync(Guid userId, bool isActive, CancellationToken ct = default) =>
        AsAdministratorAsync((sp, actor) => sp.GetRequiredService<ManageUsersUseCase>().SetActiveAsync(userId, isActive, actor, ct), ct);

    public Task<ResetPasswordResult> ResetPasswordAsync(Guid userId, CancellationToken ct = default) =>
        AsAdministratorAsync((sp, actor) => sp.GetRequiredService<ManageUsersUseCase>().ResetPasswordAsync(userId, actor, ct), ct);

    public Task<ManageUserOutcome> UnlockAsync(Guid userId, CancellationToken ct = default) =>
        AsAdministratorAsync((sp, actor) => sp.GetRequiredService<ManageUsersUseCase>().UnlockAsync(userId, actor, ct), ct);

    /// <summary>Runs the action in its own scope after checking the session against the database, not only the circuit's cached state.</summary>
    private async Task<T> AsAdministratorAsync<T>(Func<IServiceProvider, Guid, Task<T>> action, CancellationToken ct)
    {
        var user = (await auth.GetAuthenticationStateAsync()).User;
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (!user.IsInRole(nameof(UserRole.Administrator))
            || !await AuthPrincipal.IsCurrentAsync(user, services.GetRequiredService<IUserAuthenticator>(), ct)
            || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var actor))
        {
            throw new UnauthorizedAccessException("This session no longer belongs to an active administrator.");
        }
        return await action(services, actor);
    }
}
