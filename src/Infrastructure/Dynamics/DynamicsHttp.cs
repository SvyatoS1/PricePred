using System.Net;
using PricePred.Application.Common.Exceptions;

namespace PricePred.Infrastructure.Dynamics;

/// <summary>HTTP plumbing shared by the Dynamics 365 calls: one named client, and failures turned into <see cref="DynamicsSyncException"/>.</summary>
internal static class DynamicsHttp
{
    public const string ClientName = "dynamics365";

    private const int MaxBodyExcerpt = 300;

    /// <summary>Network failures and timeouts become temporary sync errors; cancellation by the caller stays cancellation.</summary>
    public static async Task<HttpResponseMessage> SendAsync(
        IHttpClientFactory httpClients, HttpRequestMessage request, string what, CancellationToken ct)
    {
        try
        {
            return await httpClients.CreateClient(ClientName).SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new DynamicsSyncException($"{what} failed: {ex.Message}", isTransient: true, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DynamicsSyncException($"{what} timed out.", isTransient: true, ex);
        }
    }

    /// <summary>
    /// An unsuccessful response as a sync error. Transient by default for 408, 429 and 5xx (the service is busy or down);
    /// other client errors are permanent unless the caller knows better.
    /// </summary>
    public static async Task<DynamicsSyncException> ErrorAsync(HttpResponseMessage response, string what, CancellationToken ct, bool? transient = null)
    {
        var status = response.StatusCode;
        var isTransient = transient ?? (status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500);
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            body = string.Empty;
        }

        var excerpt = body.Length <= MaxBodyExcerpt ? body : body[..MaxBodyExcerpt] + "…";
        var detail = string.IsNullOrWhiteSpace(excerpt) ? string.Empty : $": {excerpt.ReplaceLineEndings(" ")}";
        return new DynamicsSyncException($"{what} failed with HTTP {(int)status} ({status}){detail}", isTransient);
    }
}
