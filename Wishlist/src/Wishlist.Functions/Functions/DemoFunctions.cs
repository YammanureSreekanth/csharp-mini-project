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
            traceId = TraceContextHandler.Get(req.HttpContext)?.TraceId,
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
    /// Catch-all so browser CORS preflights reach the worker pipeline (CorsHandler answers them before this runs).
    /// </summary>
    [Function("CorsPreflight")]
    public IActionResult Preflight([HttpTrigger(AuthorizationLevel.Anonymous, "OPTIONS", Route = "{*path}")] HttpRequest req)
        => new NoContentResult();
}
