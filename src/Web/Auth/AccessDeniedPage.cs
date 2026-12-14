namespace PricePred.Web.Auth;

/// <summary>
/// What a browser shows when a signed-in user opens a page their role does not allow (a pasted link to /admin, /hangfire).
/// It keeps the 403 status; with an empty body browsers show their own bare error page instead. Plain HTML, because it is
/// written by the authentication handler, outside the component pipeline.
/// </summary>
internal static class AccessDeniedPage
{
    public const string Html = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>Access denied</title>
            <link rel="icon" type="image/svg+xml" href="/favicon.svg" />
            <link rel="stylesheet" href="/app.css" />
        </head>
        <body>
            <main class="login">
                <h1>Access denied</h1>
                <p>This section is available to administrators only.</p>
                <p><a href="/">Back to recommendations</a></p>
            </main>
        </body>
        </html>
        """;
}
