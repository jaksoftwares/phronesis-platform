using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Phronesis.Infrastructure.Identity;

namespace Phronesis.Infrastructure.Tests.Identity;

public sealed class PwnedPasswordsTests
{
    // SHA-1("password") = 5BAA61E4C9B93F3F0682250B6CF8331B7EE68FD8
    private const string Prefix = "5BAA6";
    private const string Suffix = "1E4C9B93F3F0682250B6CF8331B7EE68FD8";

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static (PwnedPasswordsClient Client, Handler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond, bool enabled = true)
    {
        var handler = new Handler(respond);
        var client = new PwnedPasswordsClient(
            new HttpClient(handler),
            Options.Create(new BreachedPasswordOptions { Enabled = enabled, BaseUrl = "https://hibp.test" }),
            NullLogger<PwnedPasswordsClient>.Instance);
        return (client, handler);
    }

    private static HttpResponseMessage Lines(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sends_only_the_first_five_hash_characters_and_asks_for_padding()
    {
        var (client, handler) = Create(_ => Lines($"{Suffix}:3861493\r\n0018A45C4D1DEF81644B54AB7F969B88D65:1"));

        (await client.IsBreachedAsync("password", Ct)).ShouldBe(true);

        var request = handler.Requests.ShouldHaveSingleItem();
        request.RequestUri!.ToString().ShouldBe($"https://hibp.test/range/{Prefix}");
        request.Headers.GetValues("Add-Padding").ShouldBe(["true"]);
        request.RequestUri.ToString().ShouldNotContain("password");
    }

    [Fact]
    public async Task Passwords_not_in_the_range_and_padding_lines_are_not_breached()
    {
        var (client, _) = Create(_ => Lines($"0018A45C4D1DEF81644B54AB7F969B88D65:1\n{Suffix}:0"));

        (await client.IsBreachedAsync("password", Ct)).ShouldBe(false);
    }

    [Fact]
    public async Task An_unreachable_service_means_unknown_not_breached()
    {
        var (failing, _) = Create(_ => throw new HttpRequestException("no route"));
        var (erroring, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        (await failing.IsBreachedAsync("password", Ct)).ShouldBeNull();
        (await erroring.IsBreachedAsync("password", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task When_switched_off_nothing_is_sent()
    {
        var (client, handler) = Create(_ => Lines(""), enabled: false);

        (await client.IsBreachedAsync("password", Ct)).ShouldBeNull();
        handler.Requests.ShouldBeEmpty();
    }
}
