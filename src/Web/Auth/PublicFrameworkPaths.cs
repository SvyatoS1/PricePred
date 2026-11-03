namespace PricePred.Web.Auth;

/// <summary>
/// Blazor's client script and its start-up list: every page loads them, the anonymous login page included, and they contain no
/// data. The framework registers these endpoints itself (they take no conventions or attributes from the app), so the fallback
/// policy lets exactly these paths through instead. The circuit hub (/_blazor, negotiate, disconnect) stays protected.
/// </summary>
internal static class PublicFrameworkPaths
{
    private static readonly HashSet<string> Paths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/_framework/blazor.web.js",
        "/_blazor/initializers",
    };

    public static bool Allows(HttpContext? context) =>
        context is not null
        && HttpMethods.IsGet(context.Request.Method)
        && context.Request.Path.Value is { } path
        && Paths.Contains(path.TrimEnd('/'));
}
