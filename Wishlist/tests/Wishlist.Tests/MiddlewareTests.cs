using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Wishlist.Functions.Middleware;

namespace Wishlist.Tests;

public class TraceResponseMiddlewareTests
{
    [Fact]
    public async Task Echoes_the_current_W3C_trace_context_in_traceresponse()
    {
        using var activity = new System.Diagnostics.Activity("test").SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C);
        activity.SetParentId("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        activity.Start();
        var ctx = new DefaultHttpContext();

        await new TraceResponseHandler().HandleAsync(ctx, () => Task.CompletedTask);

        Assert.Equal($"00-4bf92f3577b34da6a3ce929d0e0e4736-{activity.SpanId.ToHexString()}-01", ctx.Response.Headers["traceresponse"].ToString());
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", TraceResponseHandler.TraceId());
    }

    [Fact]
    public async Task Sets_nothing_without_an_activity()
    {
        System.Diagnostics.Activity.Current = null;
        var ctx = new DefaultHttpContext();

        await new TraceResponseHandler().HandleAsync(ctx, () => Task.CompletedTask);

        Assert.False(ctx.Response.Headers.ContainsKey("traceresponse"));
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
        using var activity = new System.Diagnostics.Activity("t").SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C)
            .SetParentId("00-11111111111111111111111111111111-2222222222222222-01").Start();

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
        Assert.Equal("traceresponse", ctx.Response.Headers.AccessControlExposeHeaders.ToString());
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
        var errors = new ExceptionHandler(NullLogger<ExceptionHandler>.Instance, env.Object);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/api/fail";
        using var activity = new System.Diagnostics.Activity("t").SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C)
            .SetParentId("00-55555555555555555555555555555555-6666666666666666-01").Start();
        ctx.Response.Body = new MemoryStream();

        await new TraceResponseHandler().HandleAsync(ctx, () => errors.HandleAsync(ctx, () => throw new InvalidOperationException("secret detail")));

        Assert.Equal(500, ctx.Response.StatusCode);
        Assert.StartsWith("00-55555555555555555555555555555555-", ctx.Response.Headers["traceresponse"].ToString());
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        Assert.Equal("55555555555555555555555555555555", doc.RootElement.GetProperty("traceId").GetString());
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
