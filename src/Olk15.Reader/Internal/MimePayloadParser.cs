using System.Runtime.InteropServices;
using System.Text;
using MimeKit;

namespace Olk15.Reader.Internal;

internal static class MimePayloadParser
{
    private const int MaxEntities = 4096;
    private const int MaxDepth = 32;

    internal static MimeMessage OpenMessage(ReadOnlyMemory<byte> payload, bool requireClosingBoundary)
    {
        if (!requireClosingBoundary) return Restore(payload).Message;
        var input = Normalize(payload);
        var message = Parse(CreateParser(input, payload));
        if (message.Body is not Multipart multipart || HasClosingBoundary(input.Span, multipart.Boundary))
            return message;

        message.Dispose();
        throw new InvalidDataException("Missing or misplaced multipart boundary.");
    }

    private static MimeMessage Parse(MimeParser parser)
    {
        var message = parser.ParseMessage();
        if (message.Headers.Count > 0 && message.Body != null) return message;
        message.Dispose();
        throw new InvalidDataException("Incomplete message source.");
    }

    internal static Olk15Recovery Restore(ReadOnlyMemory<byte> payload)
    {
        var input = Normalize(payload);
        var original = Parse(CreateParser(input, payload));
        try
        {
            if (original.Body is not Multipart multipart || HasClosingBoundary(input.Span, multipart.Boundary))
                return new(original, Olk15RecoveryStatus.Unchanged);

            if (!input.Equals(payload) && multipart.Boundary is { Length: > 0 } boundary &&
                MimeRealignment.TryAlign(payload.Span, out var changes) is { } aligned)
            {
                var repaired = TryReparse(aligned, boundary, changes);
                if (repaired != null)
                {
                    original.Dispose();
                    return repaired;
                }
            }
            return new(original, Olk15RecoveryStatus.MissingBoundary);
        }
        catch
        {
            original.Dispose();
            throw;
        }
    }

    private static Olk15Recovery? TryReparse(byte[] aligned, string boundary, List<AlignmentChange> changes)
    {
        var input = Normalize(aligned);
        if (!HasClosingBoundary(input.Span, boundary)) return null;

        var parser = CreateParser(input, aligned);
        var parts = new List<(MimePart Part, int Start, int End)>();
        int covered = 0;
        bool hasShiftedNonBase64Part = false;
        parser.MimeEntityEnd += (_, args) =>
        {
            if (args.Entity is not MimePart part || args.EndOffset <= changes[0].Offset) return;
            if (part.ContentTransferEncoding != ContentEncoding.Base64)
            {
                if (covered > 0 && changes[covered - 1].Shift != 0) hasShiftedNonBase64Part = true;
                return;
            }
            int start = (int)args.HeadersEndOffset, end = (int)args.EndOffset;
            int firstChange = covered;
            while (covered < changes.Count && changes[covered].Offset >= start && changes[covered].Offset < end)
                covered++;
            if (firstChange != covered || (firstChange > 0 && changes[firstChange - 1].Shift != 0))
                parts.Add((part, start, end));
        };

        MimeMessage message;
        try { message = Parse(parser); }
        catch (FormatException) { return null; }
        if (hasShiftedNonBase64Part || covered != changes.Count ||
            message.Body is not Multipart outer || outer.Boundary != boundary)
        {
            message.Dispose();
            return null;
        }

        var result = new Olk15Recovery(message, Olk15RecoveryStatus.Realigned, input, changes);
        foreach (var (part, start, end) in parts) result.Track(part, start, end);
        return result;
    }

    internal static MimeEntity OpenAttachment(ReadOnlyMemory<byte> payload)
    {
        var input = Normalize(payload);
        var parser = CreateParser(input, payload, detached: true);
        var entity = parser.ParseEntity();
        if (entity.Headers.Count > 0) return entity;
        entity.Dispose();
        throw new InvalidDataException("Missing attachment headers.");
    }

    private static MemoryStream OpenStream(ReadOnlyMemory<byte> bytes)
    {
        if (!MemoryMarshal.TryGetArray(bytes, out var segment))
            throw new InvalidOperationException("Missing MIME buffer.");
        return new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false);
    }

    private static ReadOnlyMemory<byte> Normalize(ReadOnlyMemory<byte> payload)
    {
        // Replace CR in place so MimeKit offsets still refer to the original bytes.
        int separator = payload.Span.IndexOf("\r\r"u8);
        if (separator < 0 || payload.Span[..separator].Contains((byte)'\n')) return payload;
        byte[] copy = payload.ToArray();
        for (int i = 0; i < copy.Length; i++)
            if (copy[i] == '\r' && (i + 1 == copy.Length || copy[i + 1] != '\n'))
                copy[i] = (byte)'\n';
        return copy;
    }

    private static MimeParser CreateParser(ReadOnlyMemory<byte> input,
        ReadOnlyMemory<byte> original, bool detached = false)
    {
        // Persistent parts need the backing stream after parsing.
        var parser = new MimeParser(OpenStream(input), persistent: true);
        int count = 0, depth = 0;
        parser.MimeEntityBegin += (_, _) =>
        {
            count++;
            depth++;
            if (count > MaxEntities || depth > MaxDepth)
                throw new InvalidDataException("MIME structure exceeds the reader limits.");
        };
        parser.MimeEntityEnd += (_, _) => depth--;
        if (input.Equals(original)) return parser;

        // MimeKit excludes the framing newline before a boundary from each part's range.
        parser.MimeEntityEnd += (_, args) =>
        {
            if (args.Entity is not MimePart part || part.Content is null) return;
            var encoding = part.ContentTransferEncoding;
            if (encoding is ContentEncoding.Base64 or ContentEncoding.QuotedPrintable) return;
            if (!detached && part is TextPart && encoding != ContentEncoding.Binary &&
                !part.IsAttachment) return;

            int start = (int)args.HeadersEndOffset;
            // In CR-only MIME the LF after CR CR is the first byte of the body.
            if (original.Span[..start].EndsWith("\r\r\n"u8)) start--;
            var body = original[start..(int)args.EndOffset];
            part.Content = new MimeContent(OpenStream(body), encoding);
        };
        return parser;
    }

    private static bool HasClosingBoundary(ReadOnlySpan<byte> bytes, string? boundary)
    {
        if (string.IsNullOrEmpty(boundary)) return false;
        byte[] delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        bool inBody = false, opened = false;
        foreach (var range in bytes.Split((byte)'\n'))
        {
            var line = bytes[range];
            if (line.EndsWith("\r"u8)) line = line[..^1];
            if (!inBody)
            {
                inBody = line.IsEmpty;
                continue;
            }

            line = line.TrimEnd(" \t"u8);
            if (!line.StartsWith(delimiter)) continue;
            var suffix = line[delimiter.Length..];
            if (suffix.IsEmpty) opened = true;
            else if (suffix.SequenceEqual("--"u8)) return opened;
        }
        return false;
    }
}
