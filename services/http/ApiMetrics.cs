using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Catalog.Http;

internal interface IRequestEvents
{
    bool IsEnabled();
    void Observe(HttpContext context, string operation, int status, string state);
}

internal static class ApiMetrics
{
    internal static void MeasureRequests(this WebApplication app, string service, string? callback = null,
        IRequestEvents? events = null)
    {
        var meter = app.Services.GetRequiredService<IMeterFactory>().Create("Catalog.Http");
        var requests = meter.CreateCounter<long>("catalog.http.requests", "{request}");
        var duration = meter.CreateHistogram<double>("catalog.http.duration", "s",
            advice: new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries = [0.005,0.01,0.025,0.05,0.1,0.15,0.2,0.25,0.3,0.35,0.4,0.5,0.75,1,2.5,5,10,30,60]
            });

        app.Use(async (http, next) =>
        {
            var active = events?.IsEnabled() == true ? events : null;
            if (!requests.Enabled && !duration.Enabled && active == null)
            {
                await next(http);
                return;
            }

            // Error handling can clear the selected endpoint.
            var operation = Operation(http, callback);
            var start = Stopwatch.GetTimestamp();
            var state = "faulted";
            try
            {
                await next(http);
                state = http.RequestAborted.IsCancellationRequested ? "cancelled" : "complete";
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                state = "cancelled";
                throw;
            }
            catch (TimeoutException)
            {
                state = "timeout";
                throw;
            }
            finally
            {
                Record(http, operation, start, state, active);
            }
        });

        void Record(HttpContext http, string operation, long start, string state, IRequestEvents? active)
        {
            var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            // Empty successes can finish before headers start. Interrupted requests cannot claim that status.
            var code = http.Response.HasStarted || state == "complete" ? http.Response.StatusCode : 0;
            if (code is < 100 or > 599) code = 0;
            active?.Observe(http, operation, code, state);
            TagList tags = new()
            {
                { "service", service }, { "operation", operation },
                { "status", code }, { "state", state }
            };
            requests.Add(1, tags);
            duration.Record(elapsed, tags);
        }
    }

    private static string Operation(HttpContext http, string? callback) =>
        (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText switch
        {
            "/api/v1/products" => "products",
            "/api/v1/products/{id}" => "detail",
            "/api/v1/products/{id}/offers" => "offers",
            "/api/v1/products/{id}/price-history" => "prices",
            "/api/v1/products/{id}/measurements" => "measurements",
            "/api/v1/filters" => "filters",
            "/api/v1/search" => "search",
            "/api/v1/comparisons" => "compare",
            "/media/products/{id}/{hash}.jpg" => "photo",
            "/auth/session" => "session",
            "/auth/register" => "register",
            "/auth/verify-email" => "verify_email",
            "/auth/login" => "password",
            "/auth/factor" => "factor",
            "/auth/google" => "google",
            null when callback != null && http.Request.Path == callback => "google_callback",
            "/api/v1/authenticator/setup" => "setup",
            "/api/v1/authenticator/confirm" => "confirm",
            "/api/v1/logout" => "logout",
            "/api/v1/sessions" when HttpMethods.IsDelete(http.Request.Method) => "logout_all",
            "/api/v1/sessions" => "sessions",
            "/api/v1/assistant/messages" => "assistant",
            "/api/v1/research" => "research",
            "/api/v1/research/{id}/events" => "events",
            "/api/v1/me" when HttpMethods.IsDelete(http.Request.Method) => "erase",
            "/api/v1/me" => "member",
            _ => "other"
        };
}
