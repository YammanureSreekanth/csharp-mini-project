using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Wishlist.Functions.Middleware;

namespace Wishlist.Tests;

public class TraceContextMiddlewareTests
{
    private const string Trace = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string Parent = "00f067aa0ba902b7";
    private const string TraceParent = "00-" + Trace + "-" + Parent + "-01";

    private static DefaultHttpContext NewContext(string? traceparent = null, string? baggage = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        if (traceparent is not null) ctx.Request.Headers["traceparent"] = traceparent;
        if (baggage is not null) ctx.Request.Headers["baggage"] = baggage;
        return ctx;
    }

    private static TraceContextHandler Sut() => new(NullLogger<TraceContextHandler>.Instance);

    [Fact]
    public async Task Continues_a_valid_traceparent_with_a_new_span_and_echoes_the_trace_id()
    {
        var ctx = NewContext(TraceParent);

        await Sut().HandleAsync(ctx, () => Task.CompletedTask);

        var tc = TraceContextHandler.Get(ctx)!;
        Assert.Equal(Trace, tc.TraceId);
        Assert.Equal(Parent, tc.ParentSpanId);
        Assert.Matches("^[0-9a-f]{16}$", tc.SpanId);
        Assert.NotEqual(Parent, tc.SpanId);
        Assert.Equal(Trace, ctx.Response.Headers["X-Correlation-Id"].ToString());
        Assert.Equal($"00-{Trace}-{tc.SpanId}-01", ctx.Response.Headers["traceresponse"].ToString());
    }

    [Fact]
    public async Task Starts_a_new_trace_when_traceparent_is_missing()
    {
        var ctx = NewContext();

        await Sut().HandleAsync(ctx, () => Task.CompletedTask);

        var tc = TraceContextHandler.Get(ctx)!;
        Assert.Matches("^[0-9a-f]{32}$", tc.TraceId);
        Assert.Null(tc.ParentSpanId);
    }

    [Theory]
    [InlineData("00-00000000000000000000000000000000-00f067aa0ba902b7-01")] // zero trace id
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-0000000000000000-01")] // zero parent id
    [InlineData("ff-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01")] // forbidden version
    [InlineData("00-4BF92F3577B34DA6A3CE929D0E0E4736-00f067aa0ba902b7-01")] // uppercase
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01-extra")] // v00 has no extra fields
    [InlineData("not a traceparent")]
    public async Task Ignores_invalid_traceparent_and_starts_a_new_trace(string bad)
    {
        var ctx = NewContext(bad);

        await Sut().HandleAsync(ctx, () => Task.CompletedTask);

        var tc = TraceContextHandler.Get(ctx)!;
        Assert.NotEqual(Trace, tc.TraceId);
        Assert.Null(tc.ParentSpanId);
    }

    [Fact]
    public void Future_versions_may_carry_extra_fields()
    {
        Assert.True(W3C.TryParseTraceParent($"01-{Trace}-{Parent}-01-somethingnew", out var t, out var p, out _));
        Assert.Equal((Trace, Parent), (t, p));
    }

    [Fact]
    public async Task Puts_trace_ids_baggage_values_and_the_alias_in_the_logging_scope()
    {
        var ctx = NewContext(TraceParent, "user_id=c2, call_path=BFF;prop=1, other=x%20y");
        var logger = new ScopeCapturingLogger<TraceContextHandler>();
        IDictionary<string, object>? seen = null;

        await new TraceContextHandler(logger).HandleAsync(ctx, () => { seen = logger.CurrentScope as IDictionary<string, object>; return Task.CompletedTask; });

        Assert.NotNull(seen);
        Assert.Equal(Trace, seen!["trace_id"]);
        Assert.Equal(Trace, seen["correlation_id"]);
        Assert.Equal(Parent, seen["parent_span_id"]);
        Assert.Equal(TraceContextHandler.Get(ctx)!.SpanId, seen["span_id"]);
        Assert.Equal("bff", seen["call_path"]);
        Assert.Equal("c2", seen["user_id"]);
        Assert.Contains(logger.Messages, m => m.Contains($"trace_id={Trace}"));
    }

    [Fact]
    public void Origin_header_means_direct_even_when_baggage_says_otherwise()
    {
        var ctx = NewContext(TraceParent, "user_id=c2,call_path=bff");
        ctx.Request.Headers.Origin = "https://vercel-dotnet-datadog-demo.vercel.app";

        var scope = TraceContextHandler.ScopeFor(ctx, TraceContextHandler.Resolve(ctx));

        Assert.Equal("direct", scope["call_path"]);
        Assert.Equal("origin", scope["call_path_source"]);
        Assert.Equal("https://vercel-dotnet-datadog-demo.vercel.app", scope["http_origin"]);
    }

    [Theory]
    [InlineData("call_path=bff", "bff", "baggage")]
    [InlineData("call_path=server", "server", "baggage")]
    [InlineData("call_path=direct", "unknown", "baggage-without-origin")] // a "direct" claim without a browser Origin
    [InlineData("user_id=c2", "unknown", "none")]
    public void Without_origin_the_path_comes_from_baggage(string baggage, string expected, string source)
    {
        var ctx = NewContext(TraceParent, baggage);

        var scope = TraceContextHandler.ScopeFor(ctx, TraceContextHandler.Resolve(ctx));

        Assert.Equal(expected, scope["call_path"]);
        Assert.Equal(source, scope["call_path_source"]);
        Assert.False(scope.ContainsKey("http_origin"));
    }

    [Fact]
    public void Odd_origin_values_still_mean_direct_but_are_not_logged()
    {
        var ctx = NewContext(TraceParent);
        ctx.Request.Headers.Origin = "null";

        var scope = TraceContextHandler.ScopeFor(ctx, TraceContextHandler.Resolve(ctx));

        Assert.Equal("direct", scope["call_path"]);
        Assert.False(scope.ContainsKey("http_origin"));
    }

    [Fact]
    public void Unsafe_baggage_values_are_not_trusted()
    {
        var ctx = NewContext(TraceParent, "user_id=c2%20%3Cscript%3E,call_path=admin");

        var scope = TraceContextHandler.ScopeFor(ctx, TraceContextHandler.Resolve(ctx));

        Assert.Equal("unknown", scope["call_path"]);
        Assert.False(scope.ContainsKey("user_id"));
    }

    [Fact]
    public void Legacy_custom_headers_still_work_when_baggage_is_absent()
    {
        var ctx = NewContext(TraceParent);
        ctx.Request.Headers["X-Call-Path"] = "server";
        ctx.Request.Headers["X-User-Id"] = "c5";

        var scope = TraceContextHandler.ScopeFor(ctx, TraceContextHandler.Resolve(ctx));

        Assert.Equal("server", scope["call_path"]);
        Assert.Equal("c5", scope["user_id"]);
    }

    [Fact]
    public void Baggage_parsing_decodes_values_and_ignores_properties_and_junk()
    {
        var b = W3C.ParseBaggage("a=1;p=q, b = two%2C2 ,=nokey, =spaced, c");
        Assert.Equal("1", b["a"]);
        Assert.Equal("two,2", b["b"]);
        Assert.Equal(2, b.Count);
    }
}

public class ApiKeyMiddlewareTests
{
    private const string Key = "unit-test-key";

    private static ApiKeyHandler Sut(string? key = Key, string anonGet = "/api/customers/") =>
        new(Options.Create(new ApiKeyOptions { Value = key, AnonymousGetPrefixes = anonGet }), NullLogger<ApiKeyHandler>.Instance);

    private static DefaultHttpContext Ctx(string method, string path, string? apiKey = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        if (apiKey is not null) ctx.Request.Headers[ApiKeyHandler.HeaderName] = apiKey;
        return ctx;
    }

    private static async Task<bool> Run(ApiKeyHandler sut, HttpContext ctx)
    {
        bool called = false;
        await sut.HandleAsync(ctx, () => { called = true; return Task.CompletedTask; });
        return called;
    }

    [Fact]
    public async Task Health_is_skipped_without_key() =>
        Assert.True(await Run(Sut(), Ctx("GET", "/api/health")));

    [Fact]
    public async Task Anonymous_get_prefix_is_allowed_without_key() =>
        Assert.True(await Run(Sut(), Ctx("GET", "/api/customers/c1/lists")));

    [Fact]
    public async Task Write_to_anonymous_prefix_still_needs_key()
    {
        var ctx = Ctx("POST", "/api/customers/c1/lists");
        Assert.False(await Run(Sut(), ctx));
        Assert.Equal(401, ctx.Response.StatusCode);
    }

    [Fact]
    public async Task Valid_key_passes() =>
        Assert.True(await Run(Sut(), Ctx("POST", "/api/customer/c1/list", Key)));

    [Fact]
    public async Task Wrong_key_returns_problem_details_with_correlation_id()
    {
        var ctx = Ctx("POST", "/api/customer/c1/list", "nope");
        ctx.Request.Headers["traceparent"] = "00-11111111111111111111111111111111-2222222222222222-01";
        await new TraceContextHandler(NullLogger<TraceContextHandler>.Instance).HandleAsync(ctx, () => Task.CompletedTask);

        Assert.False(await Run(Sut(), ctx));

        Assert.Equal(401, ctx.Response.StatusCode);
        Assert.StartsWith("application/problem+json", ctx.Response.ContentType);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        Assert.Equal("11111111111111111111111111111111", doc.RootElement.GetProperty("traceId").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("@Microsoft.KeyVault(VaultName=kv;SecretName=ApiKey)")]
    public async Task Fails_closed_when_key_not_configured_or_unresolved(string? configured)
    {
        // Even sending the literal (public) Key Vault reference must not authenticate.
        var ctx = Ctx("POST", "/api/customer/c1/list", configured ?? "");
        Assert.False(await Run(Sut(configured), ctx));
        Assert.Equal(401, ctx.Response.StatusCode);
    }
}

public class CorsMiddlewareTests
{
    private static CorsHandler Sut(string origins) => new(Options.Create(new CorsOptions { AllowedOrigins = origins }));

    [Theory]
    [InlineData("https://demo.vercel.app", true)]
    [InlineData("https://demo-git-main-team.vercel.app", true)]
    [InlineData("https://demo-git-main-team.vercel.app.evil.com", false)]
    [InlineData("https://evil.com", false)]
    [InlineData("http://demo.vercel.app", false)]
    public void Origin_matching(string origin, bool expected) =>
        Assert.Equal(expected, CorsHandler.IsAllowed(origin, "https://demo.vercel.app, https://demo-*-team.vercel.app"));

    [Fact]
    public void Bare_star_is_never_allowed() => Assert.False(CorsHandler.IsAllowed("https://x.com", "*"));

    [Fact]
    public async Task Preflight_from_allowed_origin_is_answered_without_calling_next()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "OPTIONS";
        ctx.Request.Headers.Origin = "http://localhost:3000";
        ctx.Request.Headers["Access-Control-Request-Method"] = "GET";
        bool called = false;

        await Sut("http://localhost:3000").HandleAsync(ctx, () => { called = true; return Task.CompletedTask; });

        Assert.False(called);
        Assert.Equal(204, ctx.Response.StatusCode);
        Assert.Contains("traceparent", ctx.Response.Headers.AccessControlAllowHeaders.ToString());
        Assert.Contains("baggage", ctx.Response.Headers.AccessControlAllowHeaders.ToString());
    }

    [Fact]
    public async Task Simple_request_exposes_correlation_header()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Headers.Origin = "http://localhost:3000";

        await Sut("http://localhost:3000").HandleAsync(ctx, () => Task.CompletedTask);

        Assert.Equal("http://localhost:3000", ctx.Response.Headers.AccessControlAllowOrigin.ToString());
        Assert.Equal("X-Correlation-Id, traceresponse", ctx.Response.Headers.AccessControlExposeHeaders.ToString());
    }

    [Fact]
    public async Task Preflight_from_unknown_origin_is_forbidden()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "OPTIONS";
        ctx.Request.Headers.Origin = "https://evil.com";
        ctx.Request.Headers["Access-Control-Request-Method"] = "POST";

        await Sut("http://localhost:3000").HandleAsync(ctx, () => Task.CompletedTask);

        Assert.Equal(403, ctx.Response.StatusCode);
        Assert.False(ctx.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
    }
}

public class PipelineTests
{
    [Fact]
    public async Task Unhandled_exception_becomes_problem_details_carrying_the_trace_id()
    {
        var env = new Mock<IHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns("Production");
        var correlation = new TraceContextHandler(NullLogger<TraceContextHandler>.Instance);
        var errors = new ExceptionHandler(NullLogger<ExceptionHandler>.Instance, env.Object);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/api/fail";
        ctx.Request.Headers["traceparent"] = "00-55555555555555555555555555555555-6666666666666666-01";
        ctx.Response.Body = new MemoryStream();

        await correlation.HandleAsync(ctx, () => errors.HandleAsync(ctx, () => throw new InvalidOperationException("secret detail")));

        Assert.Equal(500, ctx.Response.StatusCode);
        Assert.Equal("55555555555555555555555555555555", ctx.Response.Headers["X-Correlation-Id"].ToString());
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        Assert.Equal("55555555555555555555555555555555", doc.RootElement.GetProperty("traceId").GetString());
        Assert.Equal("55555555555555555555555555555555", doc.RootElement.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("secret detail", doc.RootElement.GetProperty("detail").GetString());
    }
}

/// <summary>Minimal ILogger that tracks the active scope and formatted messages.</summary>
internal sealed class ScopeCapturingLogger<T> : ILogger<T>
{
    private readonly Stack<object> _scopes = new();
    public object? CurrentScope => _scopes.Count > 0 ? _scopes.Peek() : null;
    public List<string> Messages { get; } = [];

    public IDisposable BeginScope<TState>(TState state) where TState : notnull
    {
        _scopes.Push(state);
        return new Pop(_scopes);
    }

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Messages.Add(formatter(state, exception));

    private sealed class Pop(Stack<object> s) : IDisposable { public void Dispose() => s.Pop(); }
}
