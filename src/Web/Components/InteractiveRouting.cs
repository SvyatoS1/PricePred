namespace PricePred.Web.Components;

/// <summary>Marks a page that must render as static server-side HTML (e.g. login, which sets the auth cookie during the request).</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ExcludeFromInteractiveRoutingAttribute : Attribute;

public static class InteractiveRoutingExtensions
{
    /// <summary>True for every page except those marked with <see cref="ExcludeFromInteractiveRoutingAttribute"/>.</summary>
    public static bool AcceptsInteractiveRouting(this HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<ExcludeFromInteractiveRoutingAttribute>() is null;
}
