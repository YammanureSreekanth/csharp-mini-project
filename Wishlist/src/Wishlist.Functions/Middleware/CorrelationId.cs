using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Wishlist.Functions.Middleware;

/// <summary>
/// Reads <c>X-Correlation-Id</c> from the request (or generates one), echoes it on the response,
/// stores it in <see cref="HttpContext.Items"/> and adds it to the logging scope as <c>correlation_id</c>.
/// </summary>
public sealed partial class CorrelationIdHandler(ILogger<CorrelationIdHandler> logger) : IHttpHandler
{
    public const string HeaderName = "X-Correlation-Id";
    public const string ItemKey = "correlation_id";
    /// <summary>Which route the caller used: direct (browser), bff (Next.js route handler) or server (server component).</summary>
    public const string CallPathHeader = "X-Call-Path";
    /// <summary>Demo user/customer id for per-user dashboards. Unauthenticated: used for logging only, never for access decisions.</summary>
    public const string UserIdHeader = "X-User-Id";
    private static readonly HashSet<string> KnownCallPaths = new(StringComparer.OrdinalIgnoreCase) { "direct", "bff", "server" };

    // Accept only short, header-safe ids so a caller cannot inject junk into our logs.
    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex ValidId();

    public static string? Get(HttpContext context) => context.Items.TryGetValue(ItemKey, out var v) ? v as string : null;

    public static string Resolve(HttpContext context)
    {
        string incoming = context.Request.Headers[HeaderName].ToString();
        return ValidId().IsMatch(incoming) ? incoming : Guid.NewGuid().ToString();
    }

    /// <summary>Logging-scope values for this request: correlation_id always, call_path and user_id when valid.</summary>
    public static Dictionary<string, object> ScopeFor(HttpContext context, string correlationId)
    {
        var scope = new Dictionary<string, object> { [ItemKey] = correlationId };
        string callPath = context.Request.Headers[CallPathHeader].ToString();
        scope["call_path"] = KnownCallPaths.Contains(callPath) ? callPath.ToLowerInvariant() : "unknown";
        string userId = context.Request.Headers[UserIdHeader].ToString();
        if (ValidId().IsMatch(userId)) scope["user_id"] = userId;
        return scope;
    }

    public async Task HandleAsync(HttpContext context, Func<Task> next)
    {
        string correlationId = Resolve(context);
        context.Items[ItemKey] = correlationId;
        context.Response.Headers[HeaderName] = correlationId;
        Activity.Current?.SetTag(ItemKey, correlationId);

        using (logger.BeginScope(ScopeFor(context, correlationId)))
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                await next();
            }
            finally
            {
                // correlation_id is also in the message text so it survives log routes that drop scopes
                // (e.g. FunctionAppLogs -> Event Hub -> Datadog forwarder).
                logger.LogInformation(
                    "HTTP {http_method} {http_path} responded {http_status_code} in {duration_ms} ms correlation_id={correlation_id_text}",
                    context.Request.Method, context.Request.Path.Value, context.Response.StatusCode,
                    Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1), correlationId);
            }
        }
    }
}
