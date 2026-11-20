namespace Phronesis.Api.Security;

/// <summary>
/// Settings that are fine on a laptop but dangerous on a server. Checked at startup in Staging and
/// Production; any violation stops the process with a list of what to fix (fail fast, never half-secure).
/// </summary>
internal static class ProductionGuards
{
    public static void Verify(IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsDevelopment() || environment.IsEnvironment("Testing"))
        {
            return;
        }

        var problems = new List<string>();

        if (configuration.GetValue("Database:LogSensitiveData", false))
        {
            problems.Add("Database:LogSensitiveData must be false.");
        }

        if (environment.IsProduction() && configuration.GetValue("Api:ExposeDocs", false))
        {
            problems.Add("Api:ExposeDocs must be false in Production.");
        }

        var origins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        if (origins.Length == 0)
        {
            problems.Add("Cors:AllowedOrigins must list the web app's origin.");
        }
        else if (origins.Any(o => !o.StartsWith("https://", StringComparison.Ordinal)))
        {
            problems.Add("Cors:AllowedOrigins must be HTTPS outside Development.");
        }

        if (!(configuration["Web:BaseUrl"] ?? string.Empty).StartsWith("https://", StringComparison.Ordinal))
        {
            problems.Add("Web:BaseUrl must be the web app's HTTPS origin (links in emails use it).");
        }

        if ((configuration.GetSection("Network:TrustedProxies").Get<string[]>() ?? []).Length == 0)
        {
            problems.Add("Network:TrustedProxies must include the reverse proxy, or client IPs (rate limits, audit) will be wrong.");
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"Unsafe configuration for {environment.EnvironmentName}:{Environment.NewLine} - " + string.Join($"{Environment.NewLine} - ", problems));
        }
    }
}
