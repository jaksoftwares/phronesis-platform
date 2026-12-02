using System.Collections.Concurrent;
using Phronesis.Application.Content;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Api.Tests.Infrastructure;

/// <summary>
/// The video service for API tests: tests never call Bunny Stream. Videos start uploading; a test moves them on
/// with <see cref="Report"/> as the real service would after the browser's upload and Bunny's processing.
/// </summary>
public sealed class StandInVideoHost : IVideoHost
{
    private readonly ConcurrentDictionary<string, VideoReport> videos = new(StringComparer.Ordinal);

    public bool IsConfigured { get; set; } = true;

    public Task<Result<string>> CreateAsync(string title, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString();
        videos[id] = new VideoReport(VideoState.Uploading, null);
        return Task.FromResult(Result.Success(id));
    }

    public VideoUpload Upload(string videoId, VideoKind kind, DateTimeOffset expiresAt) =>
        new("https://upload.video.test/tus", "test-library", videoId, expiresAt.ToUnixTimeSeconds(), "signature", kind);

    public Task<Result<VideoReport>> GetAsync(string videoId, CancellationToken cancellationToken) =>
        Task.FromResult(videos.TryGetValue(videoId, out var report) ? Result.Success(report) : Result.Failure<VideoReport>(VideoErrors.ServiceFailed));

    public string PlaybackUrl(string videoId, DateTimeOffset expiresAt) => $"https://player.video.test/{videoId}?expires={expiresAt.ToUnixTimeSeconds()}";

    /// <summary>What the service will report for <paramref name="videoId"/> from now on.</summary>
    public void Report(string videoId, VideoState state, int? seconds = null) => videos[videoId] = new VideoReport(state, seconds);
}
