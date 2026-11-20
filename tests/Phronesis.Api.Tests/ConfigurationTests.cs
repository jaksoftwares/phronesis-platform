using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Phronesis.Api.Observability;
using Phronesis.Api.Security;
using Serilog.Events;
using Serilog.Parsing;

namespace Phronesis.Api.Tests;

public sealed class ConfigurationTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "Phronesis.Api";

        public string ContentRootPath { get; set; } = ".";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Key, (string?)v.Value))).Build();

    private static readonly (string, string)[] SafeProduction =
    [
        ("Cors:AllowedOrigins:0", "https://phronesishomeschool.com"),
        ("Web:BaseUrl", "https://phronesishomeschool.com"),
        ("Network:TrustedProxies:0", "172.18.0.0/16"),
    ];

    [Fact]
    public void Safe_production_settings_pass() =>
        Should.NotThrow(() => ProductionGuards.Verify(Config(SafeProduction), new Env(Environments.Production)));

    [Fact]
    public void Production_refuses_unsafe_settings()
    {
        var ex = Should.Throw<InvalidOperationException>(() => ProductionGuards.Verify(
            Config(("Api:ExposeDocs", "true"), ("Database:LogSensitiveData", "true"), ("Cors:AllowedOrigins:0", "http://insecure.example")),
            new Env(Environments.Production)));

        ex.Message.ShouldContain("Api:ExposeDocs");
        ex.Message.ShouldContain("LogSensitiveData");
        ex.Message.ShouldContain("HTTPS");
        ex.Message.ShouldContain("TrustedProxies");
        ex.Message.ShouldContain("Web:BaseUrl");
    }

    [Fact]
    public void Staging_may_expose_docs() =>
        Should.NotThrow(() => ProductionGuards.Verify(Config([.. SafeProduction, ("Api:ExposeDocs", "true")]), new Env(Environments.Staging)));

    [Theory]
    [InlineData("https://*.phronesishomeschool.com")]
    [InlineData("https://phronesishomeschool.com/")]
    [InlineData("https://phronesishomeschool.com/app")]
    [InlineData("not a url")]
    public void Cors_origins_must_be_exact(string origin)
    {
        var settings = new CorsSettings { AllowedOrigins = [origin] };
        settings.Validate(new ValidationContext(settings)).ShouldNotBeEmpty();
    }

    [Fact]
    public void Log_redaction_masks_secrets_and_personal_data_including_nested_values()
    {
        var properties = new List<LogEventProperty>
        {
            new("Password", new ScalarValue("hunter2")),
            new("Email", new ScalarValue("amani@example.com")),
            new("Command", new ScalarValue("RegisterLearner")),
            new("Request", new StructureValue([
                new LogEventProperty("PhoneNumber", new ScalarValue("0712345678")),
                new LogEventProperty("Grade", new ScalarValue(8)),
            ])),
        };
        var logEvent = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null,
            new MessageTemplateParser().Parse("test"), properties);

        new RedactionEnricher().Enrich(logEvent, null!);

        logEvent.Properties["Password"].ToString().ShouldBe("\"[redacted]\"");
        logEvent.Properties["Email"].ToString().ShouldBe("\"[redacted]\"");
        logEvent.Properties["Command"].ToString().ShouldBe("\"RegisterLearner\"");
        var request = logEvent.Properties["Request"].ToString();
        request.ShouldContain("PhoneNumber: \"[redacted]\"");
        request.ShouldContain("Grade: 8");
        request.ShouldNotContain("0712345678");
    }
}
