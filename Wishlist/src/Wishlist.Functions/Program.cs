using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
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
        // Order matters: CORS answers preflights first; traceresponse is set before anything can fail;
        // the exception handler wraps the API key check and the function.
        worker.UseMiddleware<CorsMiddleware>();
        worker.UseMiddleware<TraceResponseMiddleware>();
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
        services.AddSingleton<TraceResponseHandler>();
        services.AddSingleton<ExceptionHandler>();
        services.AddSingleton<ApiKeyHandler>();

        // Serilog writes JSON to the console (local runs); its Datadog sink stays off when OTLP export is on.
        services.AddLogging(lb => lb.AddSerilog(SerilogSetup.Create(context.Configuration), dispose: true));

        // OpenTelemetry (industry standard): W3C traceparent/baggage are read and written by the SDK, spans are
        // created for each invocation, outgoing HttpClient calls and SQL queries, and ILogger logs carry the
        // trace/span ids. Where the data goes is configuration only:
        //   - OTEL_EXPORTER_OTLP_* settings -> any OTLP backend (Datadog: https://otlp.datadoghq.eu/v1/traces|logs)
        //   - APPLICATIONINSIGHTS_CONNECTION_STRING -> Azure Monitor / App Insights
        bool otlp = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"));
        bool appInsights = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING"));
        if (otlp || appInsights)
        {
            ObservabilityInfo info = SerilogSetup.Info(context.Configuration);
            IOpenTelemetryBuilder otel = services.AddOpenTelemetry()
                .UseFunctionsWorkerDefaults()
                .ConfigureResource(r => r.AddService(
                    serviceName: Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME") ?? info.Service,
                    serviceVersion: info.Version))
                .WithTracing(t =>
                {
                    t.AddHttpClientInstrumentation();
                    t.AddSqlClientInstrumentation();
                    if (otlp) t.AddOtlpExporter();
                })
                .WithLogging(
                    l => { if (otlp) l.AddOtlpExporter(); },
                    o => { o.IncludeFormattedMessage = true; o.IncludeScopes = true; });
            if (appInsights) otel.UseAzureMonitorExporter();
        }
    })
    .Build();

host.Run();
