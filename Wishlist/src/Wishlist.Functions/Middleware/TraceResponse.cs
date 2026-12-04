using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Wishlist.Functions.Middleware;

/// <summary>
/// Echoes this request's W3C trace context in the <c>traceresponse</c> header (W3C Trace Context Level 2) so callers,
/// including browsers, can show or link the trace. Trace creation and propagation are done by OpenTelemetry,
/// not here: this only reads <see cref="Activity.Current"/>.
/// </summary>
public sealed class TraceResponseHandler : IHttpHandler
{
    public const string HeaderName = "traceresponse";

    public static string? TraceId() =>
        Activity.Current is { IdFormat: ActivityIdFormat.W3C } a && a.TraceId != default ? a.TraceId.ToHexString() : null;

    public Task HandleAsync(HttpContext context, Func<Task> next)
    {
        if (Activity.Current is { IdFormat: ActivityIdFormat.W3C } a && a.TraceId != default)
        {
            string flags = a.Recorded ? "01" : "00";
            context.Response.Headers[HeaderName] = $"00-{a.TraceId.ToHexString()}-{a.SpanId.ToHexString()}-{flags}";
        }
        return next();
    }
}
