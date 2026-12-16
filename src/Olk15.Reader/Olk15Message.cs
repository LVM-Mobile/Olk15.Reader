using Olk15.Reader.Internal;

namespace Olk15.Reader;

/// <summary>Heuristic recovery of one complete UTF-16LE HTML region in a cached message.</summary>
public static class Olk15Message
{
    public const int DefaultLimit = BoundedStreamReader.DefaultLimit;

    /// <summary>Reads from the current position. Leaves the source open. Returns null for uncertain content.</summary>
    public static string? ReadHtml(Stream source, int maxBytes = DefaultLimit)
        => ExtractHtml(BoundedStreamReader.Read(source, maxBytes).Span);

    public static string? ExtractHtml(ReadOnlySpan<byte> data) => HtmlExtractor.Extract(data);
}
