using PricePred.Application.Administration;
using PricePred.Application.Recommendations;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;

namespace PricePred.Web.Dashboard;

/// <summary>
/// Everything the administrators' screens need, in one small surface (easy to fake in component tests). Each call runs in its own
/// DI scope, and each change re-checks against the database that the caller is still an active administrator: a Blazor circuit
/// can outlive the demotion of the person using it.
/// </summary>
public interface IAdminService
{
    Task<PagedResult<ProductListItem>> GetProductsAsync(ProductListQuery query, CancellationToken ct = default);

    Task<IReadOnlyList<string>> GetProductCategoriesAsync(CancellationToken ct = default);

    Task<ProductListItem?> GetProductAsync(Guid productId, CancellationToken ct = default);

    /// <param name="expectedRulesVersion">The version on screen: a concurrency check against another administrator.</param>
    /// <param name="confirmInfeasible">The administrator was shown that these rules contradict each other, and wants them anyway.</param>
    Task<UpdateProductRulesResult> SaveRulesAsync(
        Guid productId, ProductRules rules, int expectedRulesVersion, bool confirmInfeasible, CancellationToken ct = default);

    /// <summary>Queues a full recalculation (import, then every active product). False when this instance runs no background jobs.</summary>
    Task<bool> QueueRecalculationAsync(CancellationToken ct = default);

    Task<IReadOnlyList<UserListItem>> GetUsersAsync(CancellationToken ct = default);

    /// <summary>The signed-in administrator: their own row cannot be demoted, deactivated or reset.</summary>
    Task<Guid?> GetCurrentUserIdAsync();

    Task<CreateUserResult> CreateUserAsync(string email, UserRole role, CancellationToken ct = default);

    Task<ManageUserOutcome> ChangeRoleAsync(Guid userId, UserRole role, CancellationToken ct = default);

    Task<ManageUserOutcome> SetActiveAsync(Guid userId, bool isActive, CancellationToken ct = default);

    Task<ResetPasswordResult> ResetPasswordAsync(Guid userId, CancellationToken ct = default);

    Task<ManageUserOutcome> UnlockAsync(Guid userId, CancellationToken ct = default);
}
