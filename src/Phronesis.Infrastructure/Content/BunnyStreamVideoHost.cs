using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Phronesis.Application.Content;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Infrastructure.Content;

/// <summary>Bunny Stream settings (D-028). Secrets come from user-secrets or the environment, never the repository.</summary>
public sealed class BunnyStreamOptions
{
    public const string Section = "Video:BunnyStream";

    /// <summary>The video library's ID (Stream › library › API).</summary>
    public string LibraryId { get; init; } = string.Empty;

    /// <summary>The library's API key (Stream › library › API). Secret.</summary>
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>The library's token authentication key (Stream › library › Security), with embed token authentication on. Secret.</summary>
    public string TokenKey { get; init; } = string.Empty;

    public string ApiBase { get; init; } = "https://video.bunnycdn.com";

    public string EmbedBase { get; init; } = "https://iframe.mediadelivery.net/embed";

    public string UploadEndpoint { get; init; } = "https://video.bunnycdn.com/tusupload";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(LibraryId) && !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(TokenKey);
}

/// <summary>
/// Bunny Stream: videos are created through its API, uploaded by the author's browser over TUS (resumable)
/// with a signature that allows only that video, converted by Bunny, and played through its player with an
/// embed token that expires. Signatures are SHA-256 hex, as Bunny documents them:
/// upload <c>library + apiKey + expires + videoId</c>; playback <c>tokenKey + videoId + expires</c>.
/// </summary>
internal sealed partial class BunnyStreamVideoHost(HttpClient http, IOptions<BunnyStreamOptions> options, ILogger<BunnyStreamVideoHost> logger) : IVideoHost
{
    private BunnyStreamOptions Settings => options.Value;

    public bool IsConfigured => Settings.IsConfigured;

    public async Task<Result<string>> CreateAsync(string title, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, $"/library/{Settings.LibraryId}/videos");
        request.Content = JsonContent.Create(new { title = title.Length > 200 ? title[..200] : title });
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogFailed("create", (int)response.StatusCode);
                return Result.Failure<string>(VideoErrors.ServiceFailed);
            }

            var created = await response.Content.ReadFromJsonAsync<BunnyVideo>(cancellationToken);
            return string.IsNullOrWhiteSpace(created?.Guid) ? Result.Failure<string>(VideoErrors.ServiceFailed) : created.Guid;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            LogUnreachable(ex);
            return Result.Failure<string>(VideoErrors.ServiceFailed);
        }
    }

    public VideoUpload Upload(string videoId, VideoKind kind, DateTimeOffset expiresAt)
    {
        var expires = expiresAt.ToUnixTimeSeconds();
        var signature = Sha256Hex($"{Settings.LibraryId}{Settings.ApiKey}{expires.ToString(CultureInfo.InvariantCulture)}{videoId}");
        return new VideoUpload(Settings.UploadEndpoint, Settings.LibraryId, videoId, expires, signature, kind);
    }

    public async Task<Result<VideoReport>> GetAsync(string videoId, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, $"/library/{Settings.LibraryId}/videos/{Uri.EscapeDataString(videoId)}");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogFailed("status", (int)response.StatusCode);
                return Result.Failure<VideoReport>(VideoErrors.ServiceFailed);
            }

            var video = await response.Content.ReadFromJsonAsync<BunnyVideo>(cancellationToken);
            return video is null ? Result.Failure<VideoReport>(VideoErrors.ServiceFailed) : new VideoReport(StateOf(video.Status), video.Length > 0 ? video.Length : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            LogUnreachable(ex);
            return Result.Failure<VideoReport>(VideoErrors.ServiceFailed);
        }
    }

    public string PlaybackUrl(string videoId, DateTimeOffset expiresAt)
    {
        var expires = expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var token = Sha256Hex($"{Settings.TokenKey}{videoId}{expires}");
        return $"{Settings.EmbedBase.TrimEnd('/')}/{Settings.LibraryId}/{Uri.EscapeDataString(videoId)}?token={token}&expires={expires}";
    }

    /// <summary>
    /// Bunny's video status: 0 created, 1 uploaded, 2 processing, 3 transcoding, 4 finished, 5 error, 6 upload
    /// failed, 7 and 8 just-in-time encoding steps (playable soon).
    /// </summary>
    internal static VideoState StateOf(int status) => status switch
    {
        0 => VideoState.Uploading,
        4 => VideoState.Ready,
        5 or 6 => VideoState.Failed,
        _ => VideoState.Processing,
    };

    internal static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, $"{Settings.ApiBase.TrimEnd('/')}{path}");
        request.Headers.Add("AccessKey", Settings.ApiKey);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bunny Stream {Operation} returned HTTP {Status}")]
    private partial void LogFailed(string operation, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bunny Stream could not be reached")]
    private partial void LogUnreachable(Exception exception);

    private sealed record BunnyVideo(
        [property: JsonPropertyName("guid")] string? Guid,
        [property: JsonPropertyName("status")] int Status,
        [property: JsonPropertyName("length")] int Length);
}
