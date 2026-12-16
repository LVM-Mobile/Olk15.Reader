namespace Olk15.Reader.Internal;

internal static class BoundedStreamReader
{
    internal const int DefaultLimit = 32 * 1024 * 1024;

    internal static ReadOnlyMemory<byte> Read(Stream source, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        if (source.CanSeek)
        {
            long remaining = source.Length - source.Position;
            if (remaining < 0 || remaining > maxBytes)
                throw new InvalidDataException("Invalid input length.");
            byte[] data = new byte[(int)remaining];
            source.ReadExactly(data);
            return data;
        }

        using var buffer = new MemoryStream();
        Span<byte> block = stackalloc byte[8192];
        while (true)
        {
            int read = source.Read(block);
            if (read == 0) break;
            if (read > maxBytes - buffer.Length)
                throw new InvalidDataException("Input exceeds the byte limit.");
            buffer.Write(block[..read]);
        }
        return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    }
}
