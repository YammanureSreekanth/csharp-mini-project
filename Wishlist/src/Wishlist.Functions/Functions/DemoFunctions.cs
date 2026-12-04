using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Wishlist.Functions.Middleware;
using Wishlist.Functions.Observability;

namespace Wishlist.Functions;

/// <summary>Operational endpoints used by the Vercel/Datadog demo.</summary>
public class DemoFunctions(IConfiguration configuration, ILogger<DemoFunctions> logger)
{
    /// <summary>Liveness only: does not touch SQL, so it does not wake the auto-paused database.</summary>
    [Function("Health")]
    public IActionResult Health([HttpTrigger(AuthorizationLevel.Anonymous, "GET", Route = "health")] HttpRequest req)
    {
        ObservabilityInfo info = SerilogSetup.Info(configuration);
        return new OkObjectResult(new
        {
            status = "ok",
            info.Service,
            info.Env,
            info.Version,
            traceId = TraceResponseHandler.TraceId(),
            time = DateTimeOffset.UtcNow,
        });
    }

    /// <summary>Always throws, to test error logs and ProblemDetails. Disabled unless Demo:EnableFailEndpoint=true.</summary>
    [Function("Fail")]
    public IActionResult Fail([HttpTrigger(AuthorizationLevel.Anonymous, "GET", Route = "fail")] HttpRequest req)
    {
        if (!configuration.GetValue("Demo:EnableFailEndpoint", false))
            return new NotFoundResult();

        logger.LogWarning("About to throw a deliberate demo exception");
        throw new InvalidOperationException("Deliberate failure from GET /api/fail (demo).");
    }

    /// <summary>
    /// Demo-only: shows the trace headers exactly as this API received them, plus the span OpenTelemetry created for
    /// this request. Used by the web app's "How it works" page. Disabled unless Demo:EnableDebugEndpoints=true.
    /// Never returns the API key, only whether one was sent.
    /// </summary>
    [Function("DebugHeaders")]
    public IActionResult DebugHeaders([HttpTrigger(AuthorizationLevel.Anonymous, "GET", Route = "debug/headers")] HttpRequest req)
    {
        if (!configuration.GetValue("Demo:EnableDebugEndpoints", false)) return new NotFoundResult();
        string H(string name) => req.Headers[name].ToString();
        var activity = System.Diagnostics.Activity.Current;
        return new OkObjectResult(new
        {
            hop = "Wishlist API (Azure Functions, Linux)",
            received = new
            {
                traceparent = H("traceparent"),
                tracestate = H("tracestate"),
                baggage = H("baggage"),
                origin = H("Origin"),
                apiKeySent = !string.IsNullOrEmpty(H("X-Api-Key")),
                userAgent = H("User-Agent").Length > 80 ? H("User-Agent")[..80] + "…" : H("User-Agent"),
            },
            openTelemetry = new
            {
                traceId = activity?.TraceId.ToHexString(),
                spanId = activity?.SpanId.ToHexString(),
                parentSpanId = activity?.ParentSpanId.ToHexString(),
                activityName = activity?.DisplayName,
            },
        });
    }

    /// <summary>
    /// Catch-all so browser CORS preflights reach the worker pipeline (CorsHandler answers them before this runs).
    /// </summary>
    [Function("CorsPreflight")]
    public IActionResult Preflight([HttpTrigger(AuthorizationLevel.Anonymous, "OPTIONS", Route = "{*path}")] HttpRequest req)
        => new NoContentResult();
}
