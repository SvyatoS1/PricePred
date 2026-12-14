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
        <html lang="uk">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>Недостатньо прав</title>
            <link rel="icon" type="image/svg+xml" href="/favicon.svg" />
            <link rel="stylesheet" href="/app.css" />
        </head>
        <body>
            <main class="login">
                <h1>Недостатньо прав</h1>
                <p>Цей розділ доступний лише адміністраторам.</p>
                <p><a href="/">Повернутися до рекомендацій</a></p>
            </main>
        </body>
        </html>
        """;
}
