using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;

namespace Phronesis.Infrastructure.Storage;

public sealed class StorageOptions
{
    public const string Section = "Storage";

    /// <summary>Private directory (a Docker volume in production). Never served directly by the web server.</summary>
    [Required]
    public string RootPath { get; init; } = string.Empty;
}

/// <summary>
/// Private disk storage. Uploads are streamed to a temporary file while being size-limited and hashed,
/// checked against the policy's extension allow-list and magic bytes, then moved under a server-generated key
/// (<c>{policy}/{yyyy}/{MM}/{uuid}{ext}</c>). Reads accept only keys of that exact shape.
/// </summary>
internal sealed partial class LocalDiskFileStorage(IOptions<StorageOptions> options, IClock clock) : IFileStorage
{
    private const int MaxHeaderBytes = 16;

    private string Root => Path.GetFullPath(options.Value.RootPath);

    public async Task<Result<StoredFile>> SaveAsync(Stream content, string originalName, UploadPolicy policy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(policy);

        var extension = Path.GetExtension(originalName ?? string.Empty).ToLowerInvariant();
        var kind = policy.Allowed.FirstOrDefault(k => k.Extensions.Contains(extension, StringComparer.Ordinal));
        if (kind is null)
        {
            return FileErrors.TypeNotAllowed(policy.Allowed);
        }

        var tempDir = Path.Combine(Root, ".incoming");
        Directory.CreateDirectory(tempDir);
        var tempPath = Path.Combine(tempDir, Guid.NewGuid().ToString("N"));

        try
        {
            var (size, hash, header) = await CopyLimitedAsync(content, tempPath, policy.MaxBytes, cancellationToken);
            if (size < 0)
            {
                return FileErrors.TooLarge(policy.MaxBytes);
            }

            if (size == 0)
            {
                return FileErrors.Empty;
            }

            if (!kind.Matches(header))
            {
                return FileErrors.ContentMismatch;
            }

            var now = clock.UtcNow;
            var key = $"{policy.Name}/{now:yyyy}/{now:MM}/{Guid.CreateVersion7():N}{kind.Extension}";
            var finalPath = PathFor(key);
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            File.Move(tempPath, finalPath);

            return new StoredFile(key, kind.ContentType, size, hash, SafeName(originalName!));
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        if (!IsValidKey(key) || !File.Exists(PathFor(key)))
        {
            return Task.FromResult<Stream?>(null);
        }

        Stream stream = new FileStream(PathFor(key), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult<Stream?>(stream);
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        if (IsValidKey(key) && File.Exists(PathFor(key)))
        {
            File.Delete(PathFor(key));
        }

        return Task.CompletedTask;
    }

    internal static bool IsValidKey(string? key) => key is not null && KeyPattern().IsMatch(key);

    private string PathFor(string key)
    {
        var full = Path.GetFullPath(Path.Combine(Root, key));
        return full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? full
            : throw new InvalidOperationException("Resolved storage path escapes the storage root.");
    }

    /// <summary>Copies at most <paramref name="maxBytes"/>; returns size -1 if the limit was exceeded.</summary>
    private static async Task<(long Size, string Sha256, byte[] Header)> CopyLimitedAsync(
        Stream source, string path, long maxBytes, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var header = new byte[MaxHeaderBytes];
        var headerLength = 0;
        long total = 0;
        var buffer = new byte[81920];

        await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    return (-1, string.Empty, []);
                }

                if (headerLength < MaxHeaderBytes)
                {
                    var take = Math.Min(MaxHeaderBytes - headerLength, read);
                    Array.Copy(buffer, 0, header, headerLength, take);
                    headerLength += take;
                }

                sha.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }

        return (total, Convert.ToHexStringLower(sha.GetHashAndReset()), header[..headerLength]);
    }

    private static string SafeName(string originalName)
    {
        var name = Path.GetFileName(originalName.Replace('\\', '/'));
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return name.Length <= 200 ? name : name[..200];
    }

    [GeneratedRegex(@"^[a-z0-9-]+/\d{4}/\d{2}/[0-9a-f]{32}\.[a-z0-9]{1,5}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}
