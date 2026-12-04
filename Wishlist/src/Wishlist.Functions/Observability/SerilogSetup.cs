using System.Reflection;
using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Events;
using Serilog.Sinks.Datadog.Logs;
using Serilog.Templates;
using Wishlist.Functions.Middleware;

namespace Wishlist.Functions.Observability;

public sealed record ObservabilityInfo(string Service, string Env, string Version);

public static class SerilogSetup
{
    // Flat JSON with top-level attributes; trace_id/span_id come from the current OpenTelemetry Activity (@tr/@sp).
    private const string JsonTemplate =
        "{ {timestamp: @t, status: @l, message: @m, logger: SourceContext, trace_id: @tr, span_id: @sp, error: if IsDefined(@x) then {kind: TypeOf(@x), stack: @x} else undefined(), ..@p} }";

    public static ObservabilityInfo Info(IConfiguration cfg) => new(
        cfg["Observability:Service"] ?? "wishlist-api",
        cfg["Observability:Environment"] ?? "local",
        cfg["Observability:Version"] is { Length: > 0 } v ? v
            : Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0");

    /// <summary>
    /// JSON console (always) + optional direct-to-Datadog HTTP sink (Datadog:DirectLogs:Enabled).
    /// Property names follow Datadog reserved attributes: service, env, version, status.
    /// </summary>
    public static Serilog.ILogger Create(IConfiguration cfg)
    {
        ObservabilityInfo info = Info(cfg);

        LoggerConfiguration lc = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .MinimumLevel.Override("Azure", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("service", info.Service)
            .Enrich.WithProperty("env", info.Env)
            .Enrich.WithProperty("version", info.Version)
            .WriteTo.Console(new ExpressionTemplate(JsonTemplate + "\n"));

        bool directEnabled = cfg.GetValue("Datadog:DirectLogs:Enabled", false);
        string? apiKey = cfg["Datadog:ApiKey"];
        if (directEnabled && ApiKeyHandler.IsUsableSecret(apiKey))
        {
            string site = cfg["Datadog:Site"] ?? "datadoghq.eu";
            lc = lc.WriteTo.DatadogLogs(
                apiKey!,
                source: "csharp",
                service: info.Service,
                host: Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME") ?? Environment.MachineName,
                tags: [$"env:{info.Env}", $"version:{info.Version}", "route:serilog-direct"],
                configuration: new DatadogConfiguration(url: $"https://http-intake.logs.{site}", port: 443, useSSL: true, useTCP: false),
                // Small batches: Flex Consumption instances scale to zero and can drop a long buffer.
                batchSizeLimit: 50,
                batchPeriod: TimeSpan.FromSeconds(2),
                formatter: new ExpressionTemplate(JsonTemplate));
        }

        Serilog.ILogger logger = lc.CreateLogger();
        logger.Information("Serilog started: service={service_name} env={env_name} datadog_direct={datadog_direct}",
            info.Service, info.Env, directEnabled && ApiKeyHandler.IsUsableSecret(apiKey));
        return logger;
    }
}
