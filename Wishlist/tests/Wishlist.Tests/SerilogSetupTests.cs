using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Serilog.Extensions.Logging;
using Wishlist.Functions.Middleware;
using Wishlist.Functions.Observability;

namespace Wishlist.Tests;

[CollectionDefinition("console", DisableParallelization = true)]
public class ConsoleCollection;

[Collection("console")]
public class SerilogSetupTests
{
    [Fact]
    public async Task Console_json_contains_correlation_id_service_env_version()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Observability:Service"] = "wishlist-api",
            ["Observability:Environment"] = "test",
            ["Observability:Version"] = "1.2.3",
        }).Build();

        var original = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            var serilog = SerilogSetup.Create(cfg);
            using var factory = new SerilogLoggerFactory(serilog, dispose: true);
            var handler = new CorrelationIdHandler(factory.CreateLogger<CorrelationIdHandler>());
            var downstream = factory.CreateLogger("Downstream");

            var ctx = new DefaultHttpContext();
            ctx.Request.Headers[CorrelationIdHandler.HeaderName] = "json-corr-1";
            ctx.Request.Headers[CorrelationIdHandler.CallPathHeader] = "direct";
            ctx.Request.Headers[CorrelationIdHandler.UserIdHeader] = "c5";
            await handler.HandleAsync(ctx, () => { downstream.LogInformation("inside function"); return Task.CompletedTask; });
        }
        finally
        {
            Console.SetOut(original);
        }

        string line = captured.ToString().Split('\n').Single(l => l.Contains("inside function"));
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        Assert.Equal("json-corr-1", root.GetProperty("correlation_id").GetString());
        Assert.Equal("wishlist-api", root.GetProperty("service").GetString());
        Assert.Equal("test", root.GetProperty("env").GetString());
        Assert.Equal("1.2.3", root.GetProperty("version").GetString());
        Assert.Equal("Information", root.GetProperty("status").GetString());
        Assert.Equal("direct", root.GetProperty("call_path").GetString());
        Assert.Equal("c5", root.GetProperty("user_id").GetString());
    }
}
