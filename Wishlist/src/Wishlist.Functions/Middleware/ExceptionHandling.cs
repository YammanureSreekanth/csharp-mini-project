using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Wishlist.Functions.Middleware;

/// <summary>Global exception handler: logs the error and returns RFC 7807 ProblemDetails.</summary>
public sealed class ExceptionHandler(ILogger<ExceptionHandler> logger, IHostEnvironment env) : IHttpHandler
{
    public async Task HandleAsync(HttpContext context, Func<Task> next)
    {
        try
        {
            await next();
        }
        catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
        {
            logger.LogError(ex, "Unhandled exception for {http_method} {http_path}", context.Request.Method, context.Request.Path.Value);
            if (context.Response.HasStarted) throw;

            await ProblemResults.WriteAsync(context, StatusCodes.Status500InternalServerError,
                "An unexpected error occurred.",
                env.IsDevelopment() ? ex.Message : "See server logs with the correlation id.");
        }
    }
}

public static class ProblemResults
{
    public static Task WriteAsync(HttpContext context, int status, string title, string detail)
    {
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail,
            Instance = context.Request.Path.Value,
            Type = $"https://httpstatuses.io/{status}",
        };
        if (TraceContextHandler.Get(context) is { } tc)
        {
            problem.Extensions["traceId"] = tc.TraceId;
            problem.Extensions["correlationId"] = tc.TraceId;
        }

        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(problem, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json");
    }
}
