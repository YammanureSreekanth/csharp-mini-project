using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Wishlist.Functions.Interfaces;
using Wishlist.Functions.Middleware;
using Wishlist.Functions.Observability;
using Wishlist.Functions.Services;
using Wishlist.Infrastructure;
using Microsoft.Azure.Functions.Worker.Extensions.OpenApi.Extensions;

IHost? host = new HostBuilder()
    .ConfigureFunctionsWebApplication(worker =>
    {
        // Order matters: CORS answers preflights first; correlation id must exist before anything logs;
        // the exception handler sits inside the correlation scope so error logs carry correlation_id.
        worker.UseMiddleware<CorsMiddleware>();
        worker.UseMiddleware<CorrelationIdMiddleware>();
        worker.UseMiddleware<ExceptionHandlingMiddleware>();
        worker.UseMiddleware<ApiKeyMiddleware>();
    })
    .ConfigureOpenApi()
    .ConfigureServices((context, services) =>
    {
        services.AddInfrastructure(context.Configuration);
        services.AddScoped<IProductListService, ProductListService>();

        services.Configure<ApiKeyOptions>(context.Configuration.GetSection(ApiKeyOptions.Section));
        services.Configure<CorsOptions>(context.Configuration.GetSection(CorsOptions.Section));
        services.AddSingleton<CorsHandler>();
        services.AddSingleton<CorrelationIdHandler>();
        services.AddSingleton<ExceptionHandler>();
        services.AddSingleton<ApiKeyHandler>();

        // Serilog is ADDED next to the existing providers (Functions host / App Insights keep working).
        services.AddLogging(lb => lb.AddSerilog(SerilogSetup.Create(context.Configuration), dispose: true));

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING")))
        {
            services.AddOpenTelemetry()
                .UseFunctionsWorkerDefaults()
                .UseAzureMonitorExporter();
        }
    })
    .Build();

host.Run();
