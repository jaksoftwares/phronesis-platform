namespace Phronesis.Application.Abstractions;

/// <summary>Page request. Page numbers are 1-based; size is clamped to <see cref="MaxSize"/>.</summary>
public sealed record PageRequest
{
    public const int DefaultSize = 20;
    public const int MaxSize = 100;

    public PageRequest(int page = 1, int size = DefaultSize)
    {
        // The upper bound keeps Skip within an int whatever page is asked for.
        Page = Math.Clamp(page, 1, int.MaxValue / MaxSize);
        Size = Math.Clamp(size, 1, MaxSize);
    }

    public int Page { get; }

    public int Size { get; }

    public int Skip => (Page - 1) * Size;
}

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int Size, long TotalItems)
{
    public int TotalPages => Size == 0 ? 0 : (int)Math.Ceiling(TotalItems / (double)Size);
}
