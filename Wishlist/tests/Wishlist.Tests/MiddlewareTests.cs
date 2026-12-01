using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Wishlist.Functions.Middleware;

namespace Wishlist.Tests;

public class CorrelationIdMiddlewareTests
{
    private static (DefaultHttpContext ctx, MemoryStream body) NewContext()
    {
        var ctx = new DefaultHttpContext();
        var body = new MemoryStream();
        ctx.Response.Body = body;
        return (ctx, body);
    }

    [Fact]
    public async Task Generates_id_when_missing_and_echoes_it()
    {
        var (ctx, _) = NewContext();
        var sut = new CorrelationIdHandler(NullLogger<CorrelationIdHandler>.Instance);

        await sut.HandleAsync(ctx, () => Task.CompletedTask);

        string echoed = ctx.Response.Headers[CorrelationIdHandler.HeaderName].ToString();
        Assert.True(Guid.TryParse(echoed, out _));
        Assert.Equal(echoed, CorrelationIdHandler.Get(ctx));
    }

    [Fact]
    public async Task Reuses_valid_incoming_id()
    {
        var (ctx, _) = NewContext();
        ctx.Request.Headers[CorrelationIdHandler.HeaderName] = "abc-123";
        var sut = new CorrelationIdHandler(NullLogger<CorrelationIdHandler>.Instance);

        await sut.HandleAsync(ctx, () => Task.CompletedTask);

        Assert.Equal("abc-123", ctx.Response.Headers[CorrelationIdHandler.HeaderName].ToString());
    }

    [Theory]
    [InlineData("bad id with spaces")]
    [InlineData("inject\nfake-log-line")]
    [InlineData("<script>")]
    public async Task Replaces_unsafe_incoming_id(string incoming)
    {
        var (ctx, _) = NewContext();
        ctx.Request.Headers[CorrelationIdHandler.HeaderName] = incoming;
        var sut = new CorrelationIdHandler(NullLogger<CorrelationIdHandler>.Instance);

        await sut.HandleAsync(ctx, () => Task.CompletedTask);

        Assert.NotEqual(incoming, CorrelationIdHandler.Get(ctx));
        Assert.True(Guid.TryParse(CorrelationIdHandler.Get(ctx), out _));
    }

    [Fact]
    public async Task Adds_correlation_id_to_logging_scope_for_downstream_logs()
    {
        var (ctx, _) = NewContext();
        ctx.Request.Headers[CorrelationIdHandler.HeaderName] = "scope-test-1";
        var logger = new ScopeCapturingLogger<CorrelationIdHandler>();
        var sut = new CorrelationIdHandler(logger);
        object? scopeSeenByNext = null;

        await sut.HandleAsync(ctx, () => { scopeSeenByNext = logger.CurrentScope; return Task.CompletedTask; });

        var dict = Assert.IsAssignableFrom<IDictionary<string, object>>(scopeSeenByNext);
        Assert.Equal("scope-test-1", dict["correlation_id"]);
        Assert.Contains(logger.Messages, m => m.Contains("correlation_id=scope-test-1"));
    }
}

public class CallPathAndUserScopeTests
{
    [Fact]
    public void Known_call_path_and_valid_user_id_go_into_the_scope()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[CorrelationIdHandler.CallPathHeader] = "BFF";
        ctx.Request.Headers[CorrelationIdHandler.UserIdHeader] = "c2";

        var scope = CorrelationIdHandler.ScopeFor(ctx, "corr-1");

        Assert.Equal("corr-1", scope["correlation_id"]);
        Assert.Equal("bff", scope["call_path"]);
        Assert.Equal("c2", scope["user_id"]);
    }

    [Fact]
    public void Unknown_call_path_and_unsafe_user_id_are_not_trusted()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[CorrelationIdHandler.CallPathHeader] = "admin";
        ctx.Request.Headers[CorrelationIdHandler.UserIdHeader] = "c2 <script>";

        var scope = CorrelationIdHandler.ScopeFor(ctx, "corr-2");

        Assert.Equal("unknown", scope["call_path"]);
        Assert.False(scope.ContainsKey("user_id"));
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
        ctx.Items[CorrelationIdHandler.ItemKey] = "corr-401";

        Assert.False(await Run(Sut(), ctx));

        Assert.Equal(401, ctx.Response.StatusCode);
        Assert.StartsWith("application/problem+json", ctx.Response.ContentType);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        Assert.Equal("corr-401", doc.RootElement.GetProperty("correlationId").GetString());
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
        Assert.Contains("X-Correlation-Id", ctx.Response.Headers.AccessControlAllowHeaders.ToString());
    }

    [Fact]
    public async Task Simple_request_exposes_correlation_header()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Headers.Origin = "http://localhost:3000";

        await Sut("http://localhost:3000").HandleAsync(ctx, () => Task.CompletedTask);

        Assert.Equal("http://localhost:3000", ctx.Response.Headers.AccessControlAllowOrigin.ToString());
        Assert.Equal("X-Correlation-Id", ctx.Response.Headers.AccessControlExposeHeaders.ToString());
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
    public async Task Unhandled_exception_becomes_problem_details_carrying_the_request_correlation_id()
    {
        var env = new Mock<IHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns("Production");
        var correlation = new CorrelationIdHandler(NullLogger<CorrelationIdHandler>.Instance);
        var errors = new ExceptionHandler(NullLogger<ExceptionHandler>.Instance, env.Object);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/api/fail";
        ctx.Request.Headers[CorrelationIdHandler.HeaderName] = "corr-500";
        ctx.Response.Body = new MemoryStream();

        await correlation.HandleAsync(ctx, () => errors.HandleAsync(ctx, () => throw new InvalidOperationException("secret detail")));

        Assert.Equal(500, ctx.Response.StatusCode);
        Assert.Equal("corr-500", ctx.Response.Headers[CorrelationIdHandler.HeaderName].ToString());
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        Assert.Equal("corr-500", doc.RootElement.GetProperty("correlationId").GetString());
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
