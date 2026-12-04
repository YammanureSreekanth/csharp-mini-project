using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Middleware;

namespace Wishlist.Functions.Middleware;

/// <summary>Host-agnostic HTTP step. Keeps the logic unit-testable with a plain DefaultHttpContext.</summary>
public interface IHttpHandler
{
    Task HandleAsync(HttpContext context, Func<Task> next);
}

/// <summary>Adapts an <see cref="IHttpHandler"/> to the Functions worker pipeline. Non-HTTP triggers pass straight through.</summary>
public abstract class HttpHandlerMiddleware<THandler>(THandler handler) : IFunctionsWorkerMiddleware where THandler : IHttpHandler
{
    public Task Invoke(FunctionContext context, FunctionExecutionDelegate next)
    {
        HttpContext? http = context.GetHttpContext();
        return http is null ? next(context) : handler.HandleAsync(http, () => next(context));
    }
}

// Registered in Program.cs in this order: Cors -> TraceResponse -> ExceptionHandling -> ApiKey -> function.
public sealed class CorsMiddleware(CorsHandler h) : HttpHandlerMiddleware<CorsHandler>(h);
public sealed class TraceResponseMiddleware(TraceResponseHandler h) : HttpHandlerMiddleware<TraceResponseHandler>(h);
public sealed class ExceptionHandlingMiddleware(ExceptionHandler h) : HttpHandlerMiddleware<ExceptionHandler>(h);
public sealed class ApiKeyMiddleware(ApiKeyHandler h) : HttpHandlerMiddleware<ApiKeyHandler>(h);
