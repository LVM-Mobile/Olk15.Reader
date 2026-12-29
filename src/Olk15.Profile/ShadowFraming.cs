using MimeKit;
using System.Text;

namespace Olk15.Profile;

// Inventory filter only. A complete delimiter sequence cannot establish that
// the payload between two delimiters contains every byte.
internal static class ShadowFraming
{
    internal static bool Matches(Multipart root, ReadOnlySpan<byte> wire, bool includeMessages = false)
    {
        var markers = new HashSet<string>(StringComparer.Ordinal);
        var expected = new Queue<string>();
        bool Collect(Multipart multi, int depth)
        {
            string? boundary = multi.Boundary;
            if (depth > 32 || boundary is not { Length: > 0 and <= 70 } ||
                boundary.Any(c => c < 32 || c > 126) || boundary.EndsWith(' ')) return false;
            string start = "--" + boundary, end = start + "--";
            if (!markers.Add(start) || !markers.Add(end)) return false;
            foreach (var child in multi)
            {
                if (expected.Count >= 8192) return false;
                expected.Enqueue(start);
                if (includeMessages && child is MessagePart { Message.Body: Multipart body } &&
                    !Collect(body, depth + 1)) return false;
                if (child is Multipart nested && !Collect(nested, depth + 1)) return false;
            }
            expected.Enqueue(end);
            return true;
        }

        if (!Collect(root, 1)) return false;
        int candidates = 0;
        while (!wire.IsEmpty)
        {
            int split = wire.IndexOfAny((byte)'\r', (byte)'\n');
            var line = split < 0 ? wire : wire[..split];
            wire = split < 0 ? default : wire[(split + 1)..];
            if (!line.StartsWith("--"u8)) continue;
            if (++candidates > 16384) return false;
            while (!line.IsEmpty && line[^1] is 9 or 32) line = line[..^1];
            if (line.Length > 74) continue;
            var token = Encoding.ASCII.GetString(line);
            if (markers.Contains(token) && (!expected.TryDequeue(out var next) || token != next)) return false;
        }
        return expected.Count == 0;
    }
}
