using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Wishlist.Functions.Middleware;

/// <summary>The W3C trace context of one request as seen by this service.</summary>
/// <param name="TraceId">32 lowercase hex chars, shared by every hop of the request (also used as correlation id).</param>
/// <param name="SpanId">16 hex chars identifying this service's hop.</param>
/// <param name="ParentSpanId">The caller's span id from <c>traceparent</c>, or null when this service started the trace.</param>
/// <param name="Flags">Trace flags from <c>traceparent</c> ("01" = sampled).</param>
public sealed record TraceContext(string TraceId, string SpanId, string? ParentSpanId, string Flags)
{
    /// <summary>The <c>traceparent</c> value this service would send to the next hop.</summary>
    public string ToTraceParent() => $"00-{TraceId}-{SpanId}-{Flags}";
}

/// <summary>Parsing and generation for W3C Trace Context (traceparent) and W3C Baggage headers.</summary>
public static partial class W3C
{
    public const string TraceParentHeader = "traceparent";
    public const string TraceStateHeader = "tracestate";
    public const string BaggageHeader = "baggage";
    /// <summary>Draft W3C header echoing the server's trace context; browsers can read it when exposed by CORS.</summary>
    public const string TraceResponseHeader = "traceresponse";

    [GeneratedRegex("^(?<v>[0-9a-f]{2})-(?<t>[0-9a-f]{32})-(?<p>[0-9a-f]{16})-(?<f>[0-9a-f]{2})(?<rest>-.*)?$")]
    private static partial Regex TraceParentRegex();

    private const string ZeroTrace = "00000000000000000000000000000000";
    private const string ZeroSpan = "0000000000000000";

    /// <summary>Parses a traceparent per the spec: version ff is invalid, version 00 has no extra fields, ids are non-zero.</summary>
    public static bool TryParseTraceParent(string? value, out string traceId, out string parentId, out string flags)
    {
        traceId = parentId = flags = "";
        if (string.IsNullOrEmpty(value) || value.Length > 512) return false;
        Match m = TraceParentRegex().Match(value.Trim());
        if (!m.Success) return false;
        string version = m.Groups["v"].Value;
        if (version == "ff" || (version == "00" && m.Groups["rest"].Success)) return false;
        if (m.Groups["t"].Value == ZeroTrace || m.Groups["p"].Value == ZeroSpan) return false;
        (traceId, parentId, flags) = (m.Groups["t"].Value, m.Groups["p"].Value, m.Groups["f"].Value);
        return true;
    }

    public static bool IsTraceId(string? s) => s is { Length: 32 } && s != ZeroTrace && s.All(Uri.IsHexDigit) && s == s.ToLowerInvariant();

    public static string NewTraceId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    public static string NewSpanId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>Reads W3C Baggage (<c>key=value;props, key2=value2</c>). Values are percent-decoded; size is capped.</summary>
    public static Dictionary<string, string> ParseBaggage(string? header)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(header) || header.Length > 8192) return result;
        foreach (string member in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(64))
        {
            string kv = member.Split(';', 2)[0];
            int eq = kv.IndexOf('=');
            if (eq <= 0) continue;
            string key = kv[..eq].Trim();
            if (key.Length == 0) continue;
            string value;
            try { value = Uri.UnescapeDataString(kv[(eq + 1)..].Trim()); } catch (UriFormatException) { continue; }
            result.TryAdd(key, value);
        }
        return result;
    }
}

/// <summary>
/// W3C Trace Context for every request: continues the caller's <c>traceparent</c> (or starts a trace), gives this
/// service its own span id, reads <c>baggage</c> for <c>user_id</c> / <c>call_path</c>, echoes the trace id in
/// <c>X-Correlation-Id</c> and <c>traceresponse</c>, and puts trace_id / span_id / parent_span_id in the logging scope.
/// </summary>
public sealed partial class TraceContextHandler(ILogger<TraceContextHandler> logger) : IHttpHandler
{
    /// <summary>Response header carrying the trace id for callers (the browser cannot read traceparent responses).</summary>
    public const string CorrelationHeader = "X-Correlation-Id";
    private const string ItemKey = "trace_context";
    // Legacy custom headers, accepted while older clients are still deployed.
    private const string LegacyCallPathHeader = "X-Call-Path";
    private const string LegacyUserIdHeader = "X-User-Id";
    private static readonly HashSet<string> KnownCallPaths = new(StringComparer.OrdinalIgnoreCase) { "direct", "bff", "server" };

    // Short, header-safe values only, so a caller cannot inject junk into our logs.
    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex SafeValue();

    // A browser Origin: scheme://host[:port], nothing else.
    [GeneratedRegex("^https?://[A-Za-z0-9.-]{1,200}(:[0-9]{1,5})?$")]
    private static partial Regex OriginValue();

    public static TraceContext? Get(HttpContext context) => context.Items.TryGetValue(ItemKey, out var v) ? v as TraceContext : null;

    /// <summary>Continue the incoming trace when its traceparent is valid; otherwise start a new one.</summary>
    public static TraceContext Resolve(HttpContext context)
    {
        Activity? activity = Activity.Current;
        string traceId, flags = "01";
        string? parent = null;

        if (W3C.TryParseTraceParent(context.Request.Headers[W3C.TraceParentHeader].ToString(), out var t, out var p, out var f))
            (traceId, parent, flags) = (t, p, f);
        else if (activity is not null && activity.IdFormat == ActivityIdFormat.W3C && activity.TraceId != default)
            traceId = activity.TraceId.ToHexString();
        else if (context.Request.Headers[CorrelationHeader].ToString() is var legacy && W3C.IsTraceId(legacy))
            traceId = legacy;
        else
            traceId = W3C.NewTraceId();

        // Reuse the runtime's span when it belongs to the same trace, so App Insights spans line up with the logs.
        string spanId = activity is not null && activity.TraceId.ToHexString() == traceId ? activity.SpanId.ToHexString() : W3C.NewSpanId();
        return new TraceContext(traceId, spanId, parent, flags);
    }

    /// <summary>
    /// How the request reached the API. Browsers always send <c>Origin</c> on cross-origin calls and page script cannot
    /// change it, so a request with an Origin is the direct browser path. Server-side callers (BFF, server component)
    /// send none, so for them the value comes from baggage <c>call_path</c>; anything else is <c>unknown</c>.
    /// Observability only: non-browser clients can send any header.
    /// </summary>
    public static (string CallPath, string Source) CallPathFor(HttpContext context, IReadOnlyDictionary<string, string> baggage)
    {
        if (!string.IsNullOrEmpty(context.Request.Headers.Origin.ToString())) return ("direct", "origin");
        string declared = baggage.GetValueOrDefault("call_path") ?? context.Request.Headers[LegacyCallPathHeader].ToString();
        if (declared.Equals("direct", StringComparison.OrdinalIgnoreCase)) return ("unknown", "baggage-without-origin");
        return KnownCallPaths.Contains(declared) ? (declared.ToLowerInvariant(), "baggage") : ("unknown", "none");
    }

    /// <summary>Logging-scope values: trace ids always; call_path (Origin first, then baggage); user_id and origin when valid.</summary>
    public static Dictionary<string, object> ScopeFor(HttpContext context, TraceContext tc)
    {
        var scope = new Dictionary<string, object>
        {
            ["trace_id"] = tc.TraceId,
            ["span_id"] = tc.SpanId,
            ["correlation_id"] = tc.TraceId, // alias of trace_id so earlier Datadog views keep working
        };
        if (tc.ParentSpanId is not null) scope["parent_span_id"] = tc.ParentSpanId;

        Dictionary<string, string> baggage = W3C.ParseBaggage(context.Request.Headers[W3C.BaggageHeader].ToString());
        (scope["call_path"], scope["call_path_source"]) = CallPathFor(context, baggage);
        string origin = context.Request.Headers.Origin.ToString();
        if (OriginValue().IsMatch(origin)) scope["http_origin"] = origin;
        string userId = baggage.GetValueOrDefault("user_id") ?? context.Request.Headers[LegacyUserIdHeader].ToString();
        if (SafeValue().IsMatch(userId)) scope["user_id"] = userId;
        return scope;
    }

    public async Task HandleAsync(HttpContext context, Func<Task> next)
    {
        TraceContext tc = Resolve(context);
        context.Items[ItemKey] = tc;
        context.Response.Headers[CorrelationHeader] = tc.TraceId;
        context.Response.Headers[W3C.TraceResponseHeader] = tc.ToTraceParent();

        using (logger.BeginScope(ScopeFor(context, tc)))
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                await next();
            }
            finally
            {
                // trace_id is also in the message text so it survives log routes that drop scopes
                // (e.g. FunctionAppLogs -> Event Hub -> Datadog forwarder).
                logger.LogInformation(
                    "HTTP {http_method} {http_path} responded {http_status_code} in {duration_ms} ms trace_id={trace_id_text}",
                    context.Request.Method, context.Request.Path.Value, context.Response.StatusCode,
                    Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1), tc.TraceId);
            }
        }
    }
}
