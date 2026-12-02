using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Wishlist.Functions.Middleware;

public sealed class CorsOptions
{
    public const string Section = "Cors";

    /// <summary>
    /// Comma-separated exact origins, e.g. "https://my-app.vercel.app,http://localhost:3000".
    /// A "*" inside an entry matches one DNS label fragment ([a-z0-9-]+), for Vercel preview URLs:
    /// "https://my-app-*-myteam.vercel.app". A bare "*" is NOT supported on purpose.
    /// </summary>
    public string AllowedOrigins { get; set; } = "";
}

/// <summary>
/// In-app CORS for the browser's direct path. It adds Access-Control-Expose-Headers so the browser can read
/// X-Correlation-Id, which the Azure platform CORS setting cannot do.
/// In Azure the Functions host answers preflight (OPTIONS) requests itself before the worker runs, so the platform
/// CORS list must contain the same exact origins (the wishlist workflow sets it). Locally, func start lets
/// preflights through to this handler.
/// </summary>
public sealed class CorsHandler(IOptions<CorsOptions> options) : IHttpHandler
{
    private const string AllowedHeaders = "Content-Type, X-Api-Key, traceparent, tracestate, baggage, X-Correlation-Id, X-Call-Path, X-User-Id";
    private const string AllowedMethods = "GET, POST, PUT, PATCH, DELETE, OPTIONS";

    public async Task HandleAsync(HttpContext context, Func<Task> next)
    {
        string origin = context.Request.Headers.Origin.ToString();
        bool allowed = origin.Length > 0 && IsAllowed(origin, options.Value.AllowedOrigins);

        if (allowed)
        {
            var h = context.Response.Headers;
            h.AccessControlAllowOrigin = origin;
            h.AccessControlExposeHeaders = $"{TraceContextHandler.CorrelationHeader}, {W3C.TraceResponseHeader}";
            h.Vary = "Origin";
        }

        if (HttpMethods.IsOptions(context.Request.Method) && context.Request.Headers.ContainsKey("Access-Control-Request-Method"))
        {
            // Preflight: answer here, never reaches API key check or the function.
            if (allowed)
            {
                context.Response.Headers.AccessControlAllowMethods = AllowedMethods;
                context.Response.Headers.AccessControlAllowHeaders = AllowedHeaders;
                context.Response.Headers.AccessControlMaxAge = "600";
            }
            context.Response.StatusCode = allowed ? StatusCodes.Status204NoContent : StatusCodes.Status403Forbidden;
            return;
        }

        await next();
    }

    public static bool IsAllowed(string origin, string allowedCsv)
    {
        foreach (string entry in allowedCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry == "*") continue;
            if (!entry.Contains('*'))
            {
                if (string.Equals(origin, entry.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return true;
                continue;
            }
            string pattern = "^" + Regex.Escape(entry.TrimEnd('/')).Replace("\\*", "[a-z0-9-]+") + "$";
            if (Regex.IsMatch(origin, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)))
                return true;
        }
        return false;
    }
}
