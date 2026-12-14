using System.Linq.Expressions;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PricePred.Infrastructure.Jobs;
using PricePred.Web.Auth;
using PricePred.Web.Contracts;

namespace PricePred.Web.Controllers;

/// <summary>
/// Run a background job now instead of waiting for its schedule (administrators only). The job runs in the background;
/// follow it on the /hangfire dashboard. Same jobs, same safety: each still runs one at a time.
/// </summary>
[ApiController]
[Route("api/admin/jobs")]
[Authorize(Policy = AuthPrincipal.AdministratorsPolicy)]
public sealed class AdminJobsController(IServiceProvider services) : ControllerBase
{
    /// <summary>The nightly run: import prices from Dynamics 365, then recalculate every active product.</summary>
    [HttpPost("recalculate")]
    public IActionResult Recalculate() => Enqueue<PriceRecalculationJob>(j => j.RunAsync(CancellationToken.None));

    [HttpPost("dynamics-import")]
    public IActionResult ImportFromDynamics() => Enqueue<DynamicsPriceImportJob>(j => j.RunAsync(CancellationToken.None));

    [HttpPost("dynamics-push")]
    public IActionResult PushToDynamics() => Enqueue<DynamicsPushJob>(j => j.RunAsync(CancellationToken.None));

    private IActionResult Enqueue<TJob>(Expression<Func<TJob, Task>> job)
    {
        if (services.GetService<IBackgroundJobClient>() is not { } jobs)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new ReasonResponse("Background jobs are disabled on this instance (Hangfire:Enabled is false)."));
        }
        return Accepted(new JobQueuedResponse(jobs.Enqueue(job)));
    }
}
