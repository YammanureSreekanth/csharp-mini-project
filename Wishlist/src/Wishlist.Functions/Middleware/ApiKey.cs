using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Wishlist.Functions.Middleware;

public sealed class ApiKeyOptions
{
    public const string Section = "ApiKey";

    /// <summary>The shared secret. In Azure this is a Key Vault reference; never commit a real value.</summary>
    public string? Value { get; set; }

    /// <summary>Comma-separated path prefixes that GET requests may use without a key (browser direct path).</summary>
    public string AnonymousGetPrefixes { get; set; } = "";

    /// <summary>Paths that never need a key, for any method.</summary>
    public string AlwaysAnonymousPaths { get; set; } = "/api/health";
}

/// <summary>Validates <c>X-Api-Key</c>. Fails closed when no key is configured.</summary>
public sealed class ApiKeyHandler(IOptions<ApiKeyOptions> options, ILogger<ApiKeyHandler> logger) : IHttpHandler
{
    public const string HeaderName = "X-Api-Key";

    public async Task HandleAsync(HttpContext context, Func<Task> next)
    {
        if (IsAnonymousAllowed(context.Request, options.Value))
        {
            await next();
            return;
        }

        string? configured = options.Value.Value;
        if (!IsUsableSecret(configured))
        {
            logger.LogWarning("ApiKey:Value is not configured (or the Key Vault reference did not resolve); rejecting request");
            await ProblemResults.WriteAsync(context, StatusCodes.Status401Unauthorized, "Unauthorized", "API key not configured on the server.");
            return;
        }

        string supplied = context.Request.Headers[HeaderName].ToString();
        if (!FixedTimeEquals(supplied, configured!))
        {
            logger.LogWarning("Rejected request with missing or invalid {header}", HeaderName);
            await ProblemResults.WriteAsync(context, StatusCodes.Status401Unauthorized, "Unauthorized", $"Missing or invalid {HeaderName} header.");
            return;
        }

        await next();
    }

    public static bool IsAnonymousAllowed(HttpRequest request, ApiKeyOptions o)
    {
        string path = request.Path.Value ?? "";
        if (Split(o.AlwaysAnonymousPaths).Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase)))
            return true;

        return HttpMethods.IsGet(request.Method) &&
               Split(o.AnonymousGetPrefixes).Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// An unresolved Key Vault reference stays as the literal "@Microsoft.KeyVault(...)" text, which is public in the repo.
    /// Treat it as "not configured" so it can never be used as the key.
    /// </summary>
    public static bool IsUsableSecret(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.StartsWith("@Microsoft.KeyVault(", StringComparison.OrdinalIgnoreCase);

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static IEnumerable<string> Split(string csv) =>
        csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
