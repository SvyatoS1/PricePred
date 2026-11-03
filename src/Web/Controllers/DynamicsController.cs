using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PricePred.Application.Dynamics;
using PricePred.Infrastructure.Dynamics;
using PricePred.Web.Contracts;

namespace PricePred.Web.Controllers;

/// <summary>State of the Dynamics 365 sync. Sync failures never surface as errors of other endpoints; they are reported here.</summary>
[ApiController]
[Route("api/dynamics")]
[Authorize(Roles = RecommendationsController.Roles)]
public sealed class DynamicsController(
    DynamicsSyncStatusQuery status, RetryFailedPushesUseCase retryFailed, DynamicsOptions options) : ControllerBase
{
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken ct) =>
        Ok(DynamicsSyncStatusResponse.From(options.Mode, await status.GetAsync(ct)));

    /// <summary>Puts permanently failed pushes back in the delivery queue (after the cause was fixed).</summary>
    [HttpPost("pushes/retry-failed")]
    public async Task<IActionResult> RetryFailed(CancellationToken ct) =>
        Ok(new RetryFailedPushesResponse(await retryFailed.ExecuteAsync(ct)));
}
