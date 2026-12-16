using MimeKit;
using Olk15.Reader.Internal;

namespace Olk15.Reader;

/// <summary>Describes outer MIME framing only. Attachment integrity requires separate checks.</summary>
public enum Olk15RecoveryStatus { Unchanged, MissingBoundary, Realigned }

/// <summary>Owns the recovered message. Dispose after reading or exporting the message.</summary>
public sealed class Olk15Recovery : IDisposable
{
    private readonly Dictionary<MimePart, Range> affected = new();
    private readonly ReadOnlyMemory<byte> input;
    private readonly List<AlignmentChange> transitions;

    internal Olk15Recovery(MimeMessage message, Olk15RecoveryStatus status,
        ReadOnlyMemory<byte> input = default, List<AlignmentChange>? transitions = null)
    {
        Message = message;
        Status = status;
        this.input = input;
        this.transitions = transitions ?? [];
    }

    public MimeMessage Message { get; }
    public Olk15RecoveryStatus Status { get; }

    /// <summary>Snapshot of realigned Base64 parts still awaiting verified copies.</summary>
    public IReadOnlyList<MimePart> SuspectParts => affected.Keys.ToArray();

    internal void Track(MimePart part, int start, int end) => affected.Add(part, start..end);

    /// <summary>
    /// Checks surviving Base64 data before replacement. Verify the copy and display name independently.
    /// </summary>
    public bool TryReplace(MimePart part, ReadOnlySpan<byte> verifiedCopy, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(part);
        if (!affected.TryGetValue(part, out var range) ||
            !MimeRealignment.Matches(input.Span[range], verifiedCopy, range.Start.Value, transitions))
            return false;

        if (fileName != null) part.FileName = fileName;
        part.Content = new MimeContent(new MemoryStream(verifiedCopy.ToArray(), writable: false));
        part.ContentTransferEncoding = ContentEncoding.Base64;
        if (part.ContentDisposition != null) part.ContentDisposition.Size = verifiedCopy.Length;
        affected.Remove(part);
        return true;
    }

    public void Dispose() => Message.Dispose();
}
