using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Catalog.Http;

internal static class ApiResponses
{
    internal static void UseApiResponses(this WebApplication app)
    {
        app.UseExceptionHandler(failure => failure.Run(http =>
        {
            // Exception handling clears the original headers before writing the problem.
            Protect(http.Response);
            return Results.Problem(statusCode: 500).ExecuteAsync(http);
        }));
        app.Use((http, next) =>
        {
            Protect(http.Response);
            return next(http);
        });
    }

    private static void Protect(HttpResponse response)
    {
        response.Headers.CacheControl = "private, no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.ContentSecurityPolicy =
            "default-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
    }
}
