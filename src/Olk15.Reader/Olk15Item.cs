using MimeKit;
using Olk15.Reader.Internal;

namespace Olk15.Reader;

/// <summary>One classic OLK15 file. No other files are opened and no links are followed.</summary>
public sealed class Olk15Item
{
    internal Olk15Item(Olk15Kind kind) => Kind = kind;

    public Olk15Kind Kind { get; }
    public uint? RecordId { get; internal init; }
    public string? MessageId { get; internal init; }
    public string? Subject { get; internal init; }
    public string? Html { get; internal init; }

    /// <summary>Outlook may truncate the preview.</summary>
    public string? Preview { get; internal init; }
    public int? AttachmentCount { get; internal init; }

    /// <summary>iCalendar bytes with the original encoding and line breaks.</summary>
    public ReadOnlyMemory<byte> Calendar { get; internal init; }

    /// <summary>Unmodified bytes after a recognized source or attachment header.</summary>
    public ReadOnlyMemory<byte> MimePayload { get; internal init; }

    /// <summary>Reads one bounded file from the current position. Leaves the input open.</summary>
    public static Olk15Item Read(Stream source, int maxBytes = Olk15Message.DefaultLimit)
        => Olk15BinaryParser.Parse(BoundedStreamReader.Read(source, maxBytes));

    /// <summary>The caller must dispose the returned message.</summary>
    public MimeMessage OpenMessage(bool requireClosingBoundary = true)
        => MimePayloadParser.OpenMessage(PayloadFor(Olk15Kind.MessageSource), requireClosingBoundary);

    /// <summary>Reports suspect parts. Dispose the result after use.</summary>
    public Olk15Recovery RestoreMessage() => MimePayloadParser.Restore(PayloadFor(Olk15Kind.MessageSource));

    /// <summary>The caller must dispose the returned MIME entity.</summary>
    public MimeEntity OpenAttachment() => MimePayloadParser.OpenAttachment(PayloadFor(Olk15Kind.Attachment));

    private ReadOnlyMemory<byte> PayloadFor(Olk15Kind expected) => Kind == expected
        ? MimePayload
        : throw new InvalidOperationException("Incorrect OLK15 block type.");
}
