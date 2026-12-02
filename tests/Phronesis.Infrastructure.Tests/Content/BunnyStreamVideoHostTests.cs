using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Phronesis.Domain.Content;
using Phronesis.Infrastructure.Content;

namespace Phronesis.Infrastructure.Tests.Content;

/// <summary>The Bunny Stream client: requests, the signatures Bunny checks, and how its statuses are read.</summary>
public sealed class BunnyStreamVideoHostTests
{
    private static readonly BunnyStreamOptions Settings = new() { LibraryId = "12345", ApiKey = "api-key", TokenKey = "token-key" };

    private sealed class Recorder(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static (BunnyStreamVideoHost Host, Recorder Http) Host(HttpStatusCode status = HttpStatusCode.OK, string body = "{}", BunnyStreamOptions? settings = null)
    {
        var recorder = new Recorder(status, body);
        return (new BunnyStreamVideoHost(new HttpClient(recorder), Options.Create(settings ?? Settings), NullLogger<BunnyStreamVideoHost>.Instance), recorder);
    }

    [Fact]
    public void It_is_set_up_only_with_the_library_api_key_and_token_key()
    {
        Host().Host.IsConfigured.ShouldBeTrue();
        Host(settings: new BunnyStreamOptions { LibraryId = "12345", ApiKey = "api-key" }).Host.IsConfigured.ShouldBeFalse();
    }

    [Fact]
    public async Task Creating_a_video_calls_the_library_with_the_api_key()
    {
        var (host, http) = Host(body: """{"guid":"9f1c-video","status":0,"length":0}""");

        var created = await host.CreateAsync("R000042 v1: Photosynthesis", CancellationToken.None);

        created.Value.ShouldBe("9f1c-video");
        http.Last!.Method.ShouldBe(HttpMethod.Post);
        http.Last.RequestUri!.ToString().ShouldBe("https://video.bunnycdn.com/library/12345/videos");
        http.Last.Headers.GetValues("AccessKey").Single().ShouldBe("api-key");
    }

    [Fact]
    public async Task A_refused_or_unreachable_service_is_reported_not_thrown()
    {
        (await Host(HttpStatusCode.Unauthorized).Host.CreateAsync("x", CancellationToken.None)).IsFailure.ShouldBeTrue();
        (await Host(body: "not json").Host.GetAsync("v", CancellationToken.None)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Status_and_length_are_read_from_the_video()
    {
        var report = await Host(body: """{"guid":"v","status":4,"length":541}""").Host.GetAsync("v", CancellationToken.None);

        (report.Value.State, report.Value.Seconds).ShouldBe((VideoState.Ready, 541));
    }

    [Theory]
    [InlineData(0, VideoState.Uploading)]
    [InlineData(1, VideoState.Processing)]
    [InlineData(3, VideoState.Processing)]
    [InlineData(4, VideoState.Ready)]
    [InlineData(5, VideoState.Failed)]
    [InlineData(6, VideoState.Failed)]
    [InlineData(8, VideoState.Processing)]
    public void Bunny_statuses_map_to_video_states(int status, VideoState state) => BunnyStreamVideoHost.StateOf(status).ShouldBe(state);

    [Fact]
    public void Uploads_are_signed_for_one_video_until_they_expire()
    {
        var expires = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        var upload = Host().Host.Upload("video-1", VideoKind.Main, expires);

        upload.Endpoint.ShouldBe("https://video.bunnycdn.com/tusupload");
        upload.ExpiresAt.ShouldBe(1_800_000_000);
        upload.Signature.ShouldBe(BunnyStreamVideoHost.Sha256Hex("12345api-key1800000000video-1"));
        upload.Signature.ShouldMatch("^[0-9a-f]{64}$");
    }

    [Fact]
    public void Playback_links_carry_a_token_that_expires()
    {
        var url = Host().Host.PlaybackUrl("video-1", DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));

        var token = BunnyStreamVideoHost.Sha256Hex("token-keyvideo-11800000000");
        url.ShouldBe($"https://iframe.mediadelivery.net/embed/12345/video-1?token={token}&expires=1800000000");
    }
}
