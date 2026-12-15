using Phronesis.Domain.Common;

namespace Phronesis.Application.Abstractions;

/// <summary>Bytes that must appear at <see cref="Offset"/> in the file.</summary>
public sealed record MagicBytes(int Offset, byte[] Bytes);

/// <summary>
/// A file kind that may be uploaded. The first extension is canonical (used for stored keys);
/// every <see cref="Signature"/> entry must match the file's leading bytes.
/// </summary>
public sealed record FileKind(string ContentType, IReadOnlyList<string> Extensions, IReadOnlyList<MagicBytes> Signature)
{
    public string Extension => Extensions[0];

    public int BytesNeeded => Signature.Max(s => s.Offset + s.Bytes.Length);

    public bool Matches(ReadOnlySpan<byte> header)
    {
        foreach (var s in Signature)
        {
            if (header.Length < s.Offset + s.Bytes.Length || !header.Slice(s.Offset, s.Bytes.Length).SequenceEqual(s.Bytes))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// What a particular upload accepts. Every upload endpoint names a policy; there is no "accept anything" policy.
/// </summary>
public sealed record UploadPolicy(string Name, long MaxBytes, IReadOnlyList<FileKind> Allowed)
{
    public static readonly FileKind Pdf = new("application/pdf", [".pdf"], [new(0, "%PDF-"u8.ToArray())]);
    public static readonly FileKind Png = new("image/png", [".png"], [new(0, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])]);
    public static readonly FileKind Jpeg = new("image/jpeg", [".jpg", ".jpeg"], [new(0, [0xFF, 0xD8, 0xFF])]);
    public static readonly FileKind Webp = new("image/webp", [".webp"], [new(0, "RIFF"u8.ToArray()), new(8, "WEBP"u8.ToArray())]);
    public static readonly FileKind Docx = new(
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document", [".docx"], [new(0, [0x50, 0x4B, 0x03, 0x04])]);

    /// <summary>M-PESA / bank confirmation screenshots or statements submitted with manual payments.</summary>
    public static readonly UploadPolicy PaymentProof = new("payment-proofs", 5 * 1024 * 1024, [Pdf, Png, Jpeg]);

    /// <summary>Screenshots and documents sent with a support request.</summary>
    public static readonly UploadPolicy SupportAttachment = new("support", 5 * 1024 * 1024, [Pdf, Png, Jpeg, Webp]);

    /// <summary>Profile photos and small images.</summary>
    public static readonly UploadPolicy Image = new("images", 3 * 1024 * 1024, [Png, Jpeg, Webp]);

    /// <summary>Teacher verification documents (certificates, TSC, ID).</summary>
    public static readonly UploadPolicy VerificationDocument = new("verification", 10 * 1024 * 1024, [Pdf, Png, Jpeg]);

    /// <summary>Learning resources and exam-paper masters.</summary>
    public static readonly UploadPolicy LearningDocument = new("documents", 50 * 1024 * 1024, [Pdf, Docx]);
}

public sealed record StoredFile(string Key, string ContentType, long SizeBytes, string Sha256, string OriginalName);

/// <summary>
/// Private file storage. Files are never publicly addressable: they are streamed through the API after an
/// authorization check. Keys are server-generated; the client's file name is kept only as metadata.
/// </summary>
public interface IFileStorage
{
    /// <summary>Validates <paramref name="content"/> against <paramref name="policy"/> and stores it.</summary>
    Task<Result<StoredFile>> SaveAsync(Stream content, string originalName, UploadPolicy policy, CancellationToken cancellationToken);

    /// <summary>Opens a stored file, or returns null if it does not exist.</summary>
    Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken);

    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

public static class FileErrors
{
    public static readonly Error Empty = Error.Failure("files.empty", "The file is empty.");

    public static Error TooLarge(long maxBytes) =>
        Error.Failure("files.too_large", $"The file is larger than the {maxBytes / (1024 * 1024)} MB limit.");

    public static Error TypeNotAllowed(IEnumerable<FileKind> allowed) =>
        Error.Failure("files.type_not_allowed", $"Only {string.Join(", ", allowed.SelectMany(k => k.Extensions))} files are accepted.");

    public static readonly Error ContentMismatch =
        Error.Failure("files.content_mismatch", "The file's contents do not match its type.");
}
