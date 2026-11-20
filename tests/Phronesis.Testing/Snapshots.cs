namespace Phronesis.Testing;

/// <summary>
/// Committed files generated from code (API contract, permission matrix). Tests compare them with the
/// generated text; run the tests with <c>UPDATE_SNAPSHOTS=1</c> to rewrite them after an intended change.
/// </summary>
public static class Snapshots
{
    public static bool Updating =>
        Environment.GetEnvironmentVariable("UPDATE_SNAPSHOTS") == "1"
        || Environment.GetEnvironmentVariable("UPDATE_OPENAPI") == "1";

    public static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Phronesis.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root (Phronesis.slnx) not found.");
    }

    /// <summary>Returns the committed text (LF), writing <paramref name="actual"/> first when updating.</summary>
    public static async Task<string?> CommittedAsync(string relativePath, string actual, CancellationToken cancellationToken)
    {
        var path = Path.Combine(RepositoryRoot(), relativePath);
        if (Updating)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, actual, cancellationToken);
        }

        return File.Exists(path) ? (await File.ReadAllTextAsync(path, cancellationToken)).ReplaceLineEndings("\n") : null;
    }
}
