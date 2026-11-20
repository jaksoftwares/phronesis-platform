using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Phronesis.Application.Abstractions;
using Phronesis.Infrastructure.Storage;
using Phronesis.Infrastructure.Time;

namespace Phronesis.Infrastructure.Tests.Storage;

public sealed class LocalDiskFileStorageTests : IDisposable
{
    private static readonly byte[] Pdf = [.. "%PDF-1.7\n"u8.ToArray(), .. new byte[100]];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "phronesis-storage-" + Guid.NewGuid().ToString("N"));
    private readonly LocalDiskFileStorage _storage;

    public LocalDiskFileStorageTests() =>
        _storage = new LocalDiskFileStorage(
            Options.Create(new StorageOptions { RootPath = _root }),
            new SystemClock(new FakeTimeProvider(new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero))));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Phronesis.Domain.Common.Result<StoredFile>> Save(byte[] bytes, string name, UploadPolicy? policy = null) =>
        _storage.SaveAsync(new MemoryStream(bytes), name, policy ?? UploadPolicy.PaymentProof, Ct);

    [Fact]
    public async Task Stores_valid_files_under_a_server_generated_key()
    {
        var result = await Save(Pdf, @"C:\Users\me\M-PESA receipt.PDF");

        var file = result.Value;
        file.Key.ShouldMatch(@"^payment-proofs/2026/11/[0-9a-f]{32}\.pdf$");
        file.ContentType.ShouldBe("application/pdf");
        file.SizeBytes.ShouldBe(Pdf.Length);
        file.OriginalName.ShouldBe("M-PESA receipt.PDF");
        file.Sha256.Length.ShouldBe(64);

        await using var stream = (await _storage.OpenReadAsync(file.Key, Ct)).ShouldNotBeNull();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, Ct);
        copy.ToArray().ShouldBe(Pdf);
    }

    [Fact]
    public async Task Rejects_extensions_outside_the_policy() =>
        (await Save(Pdf, "notes.exe")).Error!.Code.ShouldBe("files.type_not_allowed");

    [Fact]
    public async Task Rejects_content_that_does_not_match_the_extension() =>
        (await Save(Png, "receipt.pdf")).Error!.Code.ShouldBe("files.content_mismatch");

    [Fact]
    public async Task Rejects_files_over_the_size_limit()
    {
        var policy = UploadPolicy.PaymentProof with { MaxBytes = 50 };
        (await Save(Pdf, "receipt.pdf", policy)).Error!.Code.ShouldBe("files.too_large");
        Directory.GetFiles(_root, "*", SearchOption.AllDirectories).ShouldBeEmpty("partial uploads are removed");
    }

    [Fact]
    public async Task Rejects_empty_files() =>
        (await Save([], "receipt.pdf")).Error!.Code.ShouldBe("files.empty");

    [Fact]
    public async Task Accepts_jpeg_alias_and_webp_signature()
    {
        (await Save([0xFF, 0xD8, 0xFF, 0xE0, 1, 2], "photo.jpeg", UploadPolicy.Image)).Value.Key.ShouldEndWith(".jpg");
        byte[] webp = [.. "RIFF"u8.ToArray(), 0, 0, 0, 0, .. "WEBP"u8.ToArray(), 1];
        (await Save(webp, "photo.webp", UploadPolicy.Image)).IsSuccess.ShouldBeTrue();
        byte[] wav = [.. "RIFF"u8.ToArray(), 0, 0, 0, 0, .. "WAVE"u8.ToArray(), 1];
        (await Save(wav, "photo.webp", UploadPolicy.Image)).Error!.Code.ShouldBe("files.content_mismatch");
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("payment-proofs/2026/11/../../secret.pdf")]
    [InlineData("/absolute/path.pdf")]
    [InlineData("payment-proofs/2026/11/not-a-uuid.pdf")]
    public async Task Refuses_keys_that_are_not_server_generated(string key) =>
        (await _storage.OpenReadAsync(key, Ct)).ShouldBeNull();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
