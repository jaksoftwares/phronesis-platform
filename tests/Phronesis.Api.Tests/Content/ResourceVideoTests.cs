using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Content;
using Phronesis.Application.Features;
using Phronesis.Domain.Content;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Content;

/// <summary>Video (P5.4, D-028): uploads straight to the video service, processing, preview clips and signed playback links.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ResourceVideoTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Staff = "/api/v1/admin/resources";
    private const string Review = "/api/v1/admin/content-review";
    private const string Library = "/api/v1/library/resources";

    private static readonly string[] AllChecks = ["CurriculumFit", "Accuracy", "Language", "Rights", "Safeguarding"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private StandInVideoHost Videos => factory.Services.GetRequiredService<StandInVideoHost>();

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key = 'library'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
        Videos.IsConfigured = true;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static async Task<string> StartUploadAsync(HttpClient client, Guid id, string kind = "Main")
    {
        var response = await client.PostAsJsonAsync($"{Staff}/{id}/video-upload", new { kind }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await Body(response)).GetProperty("videoId").GetString()!;
    }

    private async Task<(HttpClient Manager, Guid Id)> DraftAsync()
    {
        var (manager, _) = await factory.SignInAsAsync(Roles.ContentManager);
        var id = (await Body(await manager.PostAsJsonAsync(Staff, new { type = "Video", title = $"Photosynthesis {Guid.NewGuid():N}" }, Ct))).GetProperty("id").GetGuid();
        await manager.PutAsJsonAsync($"{Staff}/{id}/classification", new { grades = new[] { 7 }, subjects = new[] { "mathematics" } }, Ct);
        return (manager, id);
    }

    /// <summary>A published premium video, optionally with a ready preview clip.</summary>
    private async Task<(HttpClient Manager, Guid Id, string Video, string? Clip)> PublishedAsync(bool clip)
    {
        var (manager, id) = await DraftAsync();
        var video = await StartUploadAsync(manager, id);
        Videos.Report(video, VideoState.Ready, 600);
        string? clipId = null;
        if (clip)
        {
            clipId = await StartUploadAsync(manager, id, "Preview");
            Videos.Report(clipId, VideoState.Ready, 90);
        }

        await manager.PostAsync($"{Staff}/{id}/videos/refresh", null, Ct);
        (await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var (reviewer, _) = await factory.SignInAsAsync(Roles.AcademicReviewer);
        await reviewer.PostAsync($"{Review}/{id}/start", null, Ct);
        await reviewer.PutAsJsonAsync($"{Review}/{id}/checks", new { checks = AllChecks }, Ct);
        await reviewer.PostAsJsonAsync($"{Review}/{id}/approve", new { }, Ct);
        (await manager.PostAsJsonAsync($"{Staff}/{id}/publish", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return (manager, id, video, clipId);
    }

    [Fact]
    public async Task A_video_uploads_straight_to_the_service_and_is_sent_for_review_once_processed()
    {
        var (manager, id) = await DraftAsync();
        (await Code(await Pdfs.UploadAsync(manager, Staff, id, ct: Ct))).ShouldBe("common.validation_failed", "videos aren't PDFs");
        (await Code(await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct))).ShouldBe("common.validation_failed");

        var upload = await Body(await manager.PostAsJsonAsync($"{Staff}/{id}/video-upload", new { kind = "Main" }, Ct));
        var video = upload.GetProperty("videoId").GetString()!;
        upload.GetProperty("endpoint").GetString().ShouldStartWith("https://");
        upload.GetProperty("signature").GetString().ShouldNotBeNullOrEmpty();

        var detail = await Body(await manager.GetAsync($"{Staff}/{id}", Ct));
        detail.GetProperty("versions")[0].GetProperty("video").GetProperty("state").GetString().ShouldBe("Uploading");
        (await Code(await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct))).ShouldBe("common.validation_failed", "still uploading");

        Videos.Report(video, VideoState.Processing);
        (await Body(await manager.PostAsync($"{Staff}/{id}/videos/refresh", null, Ct))).GetProperty("versions")[0].GetProperty("video").GetProperty("state").GetString().ShouldBe("Processing");

        // The background check picks up the finished video without anyone asking.
        Videos.Report(video, VideoState.Ready, 540);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<ICommandHandler<RefreshVideosInProgress, int>>().Handle(new RefreshVideosInProgress(), Ct)).IsSuccess.ShouldBeTrue();
        }

        var ready = (await Body(await manager.GetAsync($"{Staff}/{id}", Ct))).GetProperty("versions")[0].GetProperty("video");
        (ready.GetProperty("state").GetString(), ready.GetProperty("seconds").GetInt32()).ShouldBe(("Ready", 540));
        (await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_preview_clip_must_be_ready_and_short()
    {
        var (manager, id) = await DraftAsync();
        Videos.Report(await StartUploadAsync(manager, id), VideoState.Ready, 600);
        var clip = await StartUploadAsync(manager, id, "Preview");
        Videos.Report(clip, VideoState.Ready, 400);
        await manager.PostAsync($"{Staff}/{id}/videos/refresh", null, Ct);

        (await Code(await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct))).ShouldBe("common.validation_failed", "a preview clip is at most 3 minutes");
        Videos.Report(await StartUploadAsync(manager, id, "Preview"), VideoState.Failed);
        await manager.PostAsync($"{Staff}/{id}/videos/refresh", null, Ct);
        (await Code(await manager.PostAsJsonAsync($"{Staff}/{id}/submit", new { }, Ct))).ShouldBe("common.validation_failed");
    }

    [Fact]
    public async Task Learners_without_premium_watch_only_the_preview_clip_and_every_playback_is_logged()
    {
        var (manager, id, video, clip) = await PublishedAsync(clip: true);
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);

        var preview = await Body(await learner.GetAsync($"{Library}/{id}/file-link", Ct));
        (preview.GetProperty("format").GetString(), preview.GetProperty("mode").GetString()).ShouldBe(("Video", "Preview"));
        preview.GetProperty("url").GetString()!.ShouldContain(clip!);
        preview.GetProperty("url").GetString()!.ShouldNotContain(video, Case.Sensitive, customMessage: "the full video never reaches them");
        var access = (await Body(await learner.GetAsync($"{Library}/{id}", Ct))).GetProperty("access");
        (access.GetProperty("mode").GetString(), access.GetProperty("previewSeconds").GetInt32()).ShouldBe(("Preview", 90));

        var staff = await Body(await manager.GetAsync($"{Library}/{id}/file-link", Ct));
        (staff.GetProperty("mode").GetString(), staff.GetProperty("url").GetString()!.Contains(video, StringComparison.Ordinal)).ShouldBe(("View", true));

        var (_, noClip, _, _) = await PublishedAsync(clip: false);
        (await Code(await learner.GetAsync($"{Library}/{noClip}/file-link", Ct))).ShouldBe("content.locked");

        await using var scope = factory.Services.CreateAsyncScope();
        var log = await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Set<ResourceFileAccess>().Where(a => a.ResourceId == id).ToListAsync(Ct);
        log.Select(a => a.Mode).ShouldBe([FileAccessMode.Preview, FileAccessMode.View], ignoreOrder: true);
    }

    [Fact]
    public async Task Without_the_video_services_keys_the_platform_says_video_hosting_isnt_set_up()
    {
        var (manager, id) = await DraftAsync();
        Videos.IsConfigured = false;
        try
        {
            var refused = await manager.PostAsJsonAsync($"{Staff}/{id}/video-upload", new { kind = "Main" }, Ct);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await Code(refused)).ShouldBe("content.video_unavailable");
        }
        finally
        {
            Videos.IsConfigured = true;
        }
    }
}
