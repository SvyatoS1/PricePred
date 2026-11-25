namespace PricePred.Application.Common.Exceptions;

/// <summary>
/// A call to the ERP (Odoo, Dynamics 365, ...) failed. <see cref="IsTransient"/> says whether trying again later can help (service down, timeout,
/// throttling) or not (bad credentials, unknown product, rejected price): transient failures are retried with backoff,
/// permanent ones are parked as Failed until a person looks at them.
/// </summary>
public sealed class ErpSyncException(string message, bool isTransient, Exception? innerException = null)
    : Exception(message, innerException)
{
    public bool IsTransient { get; } = isTransient;
}
