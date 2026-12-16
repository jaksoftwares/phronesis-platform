using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Domain.Admin;
using Phronesis.Infrastructure.Email;
using Phronesis.Infrastructure.Email.Templates;

namespace Phronesis.Infrastructure.Tests.Email;

/// <summary>A template written in C# (tests have no Razor SDK); real templates are .razor files.</summary>
public sealed class WelcomeTemplate : ComponentBase
{
    [Parameter] public string Name { get; set; } = string.Empty;

    [Parameter] public string Link { get; set; } = string.Empty;

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<EmailLayout>(0);
        builder.AddComponentParameter(1, nameof(EmailLayout.Title), "Welcome");
        builder.AddComponentParameter(2, nameof(EmailLayout.Preview), "Your account is ready.");
        builder.AddComponentParameter(3, nameof(EmailLayout.ChildContent), (RenderFragment)(b =>
        {
            b.OpenElement(0, "p");
            b.AddContent(1, $"Hello {Name},");
            b.CloseElement();
            b.OpenComponent<EmailButton>(2);
            b.AddComponentParameter(3, nameof(EmailButton.Href), Link);
            b.AddComponentParameter(4, nameof(EmailButton.ChildContent), (RenderFragment)(c => c.AddContent(0, "Open Phronesis")));
            b.CloseComponent();
        }));
        builder.CloseComponent();
    }
}

public sealed class EmailRenderingTests
{
    private sealed class Configured(PlatformSnapshot snapshot) : IPlatformConfiguration
    {
        public Task<PlatformSnapshot> CurrentAsync(CancellationToken cancellationToken) => Task.FromResult(snapshot);

        public void Invalidate()
        {
        }
    }

    private static async Task<EmailMessage> Render(string name, OrganisationDetails? organisation = null)
    {
        var snapshot = organisation is null ? PlatformSnapshot.Default : PlatformSnapshot.Default with { Organisation = organisation };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IPlatformConfiguration>(new Configured(snapshot)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var subject = new RazorEmailRenderer(renderer);
        return await subject.RenderAsync<WelcomeTemplate>(
            new EmailAddress("learner@example.com"),
            "Welcome to Phronesis",
            new Dictionary<string, object?> { ["Name"] = name, ["Link"] = "https://phronesishomeschool.com/start" });
    }

    [Fact]
    public async Task Renders_the_branded_layout_with_both_bodies()
    {
        var message = await Render("Amani");

        message.Subject.ShouldBe("Welcome to Phronesis");
        message.HtmlBody.ShouldStartWith("<!DOCTYPE html>");
        message.HtmlBody.ShouldContain("PHRONESIS HOMESCHOOL");
        message.HtmlBody.ShouldContain("#C01B22");
        message.HtmlBody.ShouldContain("Hello Amani,");

        message.TextBody.ShouldContain("Welcome");
        message.TextBody.ShouldContain("Hello Amani,");
        message.TextBody.ShouldContain("Open Phronesis (https://phronesishomeschool.com/start)");
        message.TextBody.ShouldNotContain("<");
    }

    [Fact]
    public async Task The_organisation_profile_heads_and_signs_every_email()
    {
        (await Render("Amani")).TextBody.ShouldContain("Phronesis Homeschool, Kenya");

        var message = await Render("Amani", new OrganisationDetails("Phronesis Academy", Email: "hello@example.com", Phone: "+254712345678", Address: "Ngong Road, Nairobi"));
        message.HtmlBody.ShouldContain("PHRONESIS ACADEMY");
        message.TextBody.ShouldContain("Phronesis Academy, Ngong Road, Nairobi, +254712345678, hello@example.com");
        message.TextBody.ShouldNotContain("Phronesis Homeschool, Kenya");
    }

    [Fact]
    public async Task Html_encodes_parameters()
    {
        var message = await Render("<script>alert(1)</script>");
        message.HtmlBody.ShouldNotContain("<script>");
        message.HtmlBody.ShouldContain("&lt;script&gt;");
    }

    [Fact]
    public async Task Rejects_types_that_are_not_components()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        await Should.ThrowAsync<ArgumentException>(() =>
            new RazorEmailRenderer(renderer).RenderAsync<string>(new EmailAddress("a@b.c"), "x", new Dictionary<string, object?>()));
    }
}
