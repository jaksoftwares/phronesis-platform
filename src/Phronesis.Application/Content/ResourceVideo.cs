using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

/// <summary>What the video service reports about one video.</summary>
public sealed record VideoReport(VideoState State, int? Seconds);

/// <summary>
/// Everything the author's browser needs to upload a video straight to the video service (resumable, so large
/// files survive a dropped connection). The signature lets it upload that one video, until it expires.
/// </summary>
public sealed record VideoUpload(string Endpoint, string LibraryId, string VideoId, long ExpiresAt, string Signature, VideoKind Kind);

/// <summary>
/// The video service (D-028, Bunny Stream). Videos are uploaded straight from the browser, converted to the
/// sizes learners stream, and played only through signed links that expire. Until its keys are configured the
/// platform runs without video: uploads and playback say video hosting isn't set up.
/// </summary>
public interface IVideoHost
{
    bool IsConfigured { get; }

    /// <summary>Creates an empty video and returns its ID.</summary>
    Task<Result<string>> CreateAsync(string title, CancellationToken cancellationToken);

    VideoUpload Upload(string videoId, VideoKind kind, DateTimeOffset expiresAt);

    Task<Result<VideoReport>> GetAsync(string videoId, CancellationToken cancellationToken);

    /// <summary>A player address for the video that works only until <paramref name="expiresAt"/>.</summary>
    string PlaybackUrl(string videoId, DateTimeOffset expiresAt);
}

public static class VideoErrors
{
    public static readonly Error NotSetUp = Error.Conflict(
        "content.video_unavailable", "Video hosting isn't set up yet. An administrator needs to add the video service's keys.");

    public static readonly Error ServiceFailed = Error.Failure(
        "content.video_service", "The video service didn't respond as expected. Try again in a moment.");

    public static readonly Error NotReady = Error.Conflict("content.video_processing", "The video isn't ready to play yet. It is still uploading or being processed.");
}

// ---------------------------------------------------------------- upload

/// <summary>
/// Starts a video upload for the working version: creates the video at the service and returns what the browser
/// needs to send it there directly (valid for 2 hours). The video then shows as uploading, then processing.
/// </summary>
[Audited("content.video_upload")]
public sealed record StartResourceVideoUpload(Guid Id, VideoKind Kind) : ICommand<VideoUpload>;

internal sealed class StartResourceVideoUploadHandler(ResourceEditing editing, IVideoHost videos, IAuditTrail audit, IClock clock)
    : ICommandHandler<StartResourceVideoUpload, VideoUpload>
{
    public static readonly TimeSpan UploadWindow = TimeSpan.FromHours(2);

    public async Task<Result<VideoUpload>> Handle(StartResourceVideoUpload command, CancellationToken ct)
    {
        var found = await editing.Access.EditableAsync(editing.Repository, command.Id, ct);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var resource = found.Value;
        if (!resource.IsEditable)
        {
            return ResourceErrors.NotEditable;
        }

        if (!Resource.IsVideo(resource.Type))
        {
            return ContentErrors.Invalid("video", "Only videos and animations have video. Upload a PDF instead.");
        }

        if (!videos.IsConfigured)
        {
            return VideoErrors.NotSetUp;
        }

        var label = command.Kind == VideoKind.Preview ? " (preview clip)" : string.Empty;
        var created = await videos.CreateAsync($"{resource.Reference} v{resource.Working.Number}{label}: {resource.Title}", ct);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var started = resource.StartVideoUpload(command.Kind, created.Value);
        if (started.IsFailure)
        {
            return started.Error;
        }

        audit.Record("content.video_upload", "Resource", resource.Id.ToString(), null, new { Version = resource.Working.Number, command.Kind, VideoId = created.Value });
        return videos.Upload(created.Value, command.Kind, clock.UtcNow.Add(UploadWindow));
    }
}

/// <summary>Asks the video service how the working version's videos are doing, instead of waiting for the next check.</summary>
public sealed record RefreshResourceVideos(Guid Id) : ICommand<ResourceDetail>;

internal sealed class RefreshResourceVideosHandler(ResourceEditing editing, IVideoHost videos) : ICommandHandler<RefreshResourceVideos, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(RefreshResourceVideos command, CancellationToken ct)
    {
        var resource = await editing.Repository.FindAsync(command.Id, ct);
        if (resource is null || !(editing.Access.IsStaff || resource.AuthorUserId == editing.Access.UserId))
        {
            return ContentErrors.NotFound;
        }

        if (!videos.IsConfigured)
        {
            return VideoErrors.NotSetUp;
        }

        var refreshed = await VideoStates.RefreshAsync(resource, videos, ct);
        return refreshed.IsFailure ? refreshed.Error : await editing.SavedAsync("content.video_refresh", resource, null, null, ct);
    }
}

/// <summary>Run by the background work every minute: brings videos still uploading or processing up to date.</summary>
public sealed record RefreshVideosInProgress : ICommand<int>;

internal sealed class RefreshVideosInProgressHandler(IResourceRepository repository, IVideoHost videos) : ICommandHandler<RefreshVideosInProgress, int>
{
    public async Task<Result<int>> Handle(RefreshVideosInProgress command, CancellationToken ct)
    {
        if (!videos.IsConfigured)
        {
            return 0;
        }

        var resources = await repository.WithVideosInProgressAsync(ct);
        foreach (var resource in resources)
        {
            // One failing video mustn't stop the others; it is tried again next time.
            await VideoStates.RefreshAsync(resource, videos, ct);
        }

        return resources.Count;
    }
}

internal static class VideoStates
{
    public static async Task<Result> RefreshAsync(Resource resource, IVideoHost videos, CancellationToken ct)
    {
        var pending = resource.Versions
            .SelectMany(v => new[] { (v.VideoId, v.VideoState), (VideoId: v.PreviewVideoId, VideoState: v.PreviewVideoState) })
            .Where(x => x.VideoId is not null && x.VideoState is VideoState.Uploading or VideoState.Processing)
            .Select(x => x.VideoId!).Distinct().ToList();
        foreach (var id in pending)
        {
            var report = await videos.GetAsync(id, ct);
            if (report.IsFailure)
            {
                return Result.Failure(report.Error);
            }

            resource.RecordVideoState(id, report.Value.State, report.Value.Seconds);
        }

        return Result.Success();
    }
}
