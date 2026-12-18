using System.Buffers.Binary;
using System.Text;
using MimeKit;
using Xunit;

namespace Olk15.Reader.Tests;

public class ItemTests
{
    private static byte[] Header(bool message)
    {
        byte[] buffer = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, 0x0dd0);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), 0x7f01);
        buffer[8] = message ? (byte)1 : (byte)2;
        buffer[12] = message ? (byte)42 : (byte)3;
        if (message) buffer[16] = 3;
        return buffer;
    }

    private static byte[] Record(params (uint Tag, byte[] Data)[] fields)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(Header(true));
        writer.Write(fields.Length);
        writer.Write(12 + fields.Length * 8);
        writer.Write(fields.Sum(f => f.Data.Length));
        foreach (var field in fields)
        {
            writer.Write(field.Tag);
            writer.Write(field.Data.Length);
        }
        foreach (var field in fields) writer.Write(field.Data);
        return buffer.ToArray();
    }

    private static byte[] Block(string kind, byte[] data)
    {
        var header = Header(false);
        Encoding.ASCII.GetBytes(kind).CopyTo(header, 32);
        return [.. header, .. data];
    }

    private static Olk15Item Read(byte[] data)
    {
        using var input = new MemoryStream(data);
        return Olk15Item.Read(input);
    }

    [Fact]
    public void DescriptorsPreserveFieldRolesAndMalformedPositions()
    {
        byte[] block = new byte[20];
        block[0] = 3;
        var valid = Record((0x1400012c, block), (0x1e00013e, "png"u8.ToArray()),
            (0x1e00013f, "image/png"u8.ToArray()), (0x1f000134, Encoding.Unicode.GetBytes("фото.png")),
            (0x1e000140, "photo@test"u8.ToArray()))[40..];
        var invalid = Record((0x1400012c, block), (0x1400012c, block))[40..];
        byte[] list = [2, 0, 0, 0, (byte)valid.Length, 0, (byte)invalid.Length, 0, .. valid, .. invalid];
        var item = Read(Record((0x0d000021, list)));
        Assert.Equal(2, item.AttachmentCount);
        Assert.Equal(new AttachmentDescriptor(Convert.ToHexString(block), "png", "image/png", "фото.png", "photo@test"),
            item.AttachmentDescriptors[0]);
        Assert.Null(item.AttachmentDescriptors[1]);
    }

    [Fact]
    public void ReadsDirectoryAndPreservesBothAlternatives()
    {
        byte[] calendar = [.. "BEGIN:VCALENDAR\r\nSUMMARY:"u8, 0xff, .. "\r\nEND:VCALENDAR\r\n"u8];
        var html = Encoding.Unicode.GetBytes("<html>🌍</html>");
        var item = Read(Record((0x1234, html), (0x1f000001, Encoding.Unicode.GetBytes("Test")),
            (0x1e000002, "id@example.invalid"u8.ToArray()), (0x1f00001e, html), (0x1e000023, calendar)));
        Assert.Equal(Olk15Kind.Message, item.Kind);
        Assert.Equal(42u, item.RecordId);
        Assert.Equal("Test", item.Subject);
        Assert.Equal("id@example.invalid", item.MessageId);
        Assert.Equal("<html>🌍</html>", item.Html);
        Assert.Equal(calendar, item.Calendar.ToArray());
        Assert.Throws<InvalidOperationException>(() => item.OpenMessage());
    }

    [Fact]
    public void KeepsCalendarWithoutHtml()
    {
        var calendar = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nEND:VEVENT\r\nEND:VCALENDAR"u8.ToArray();
        var item = Read(Record((0x1f00001e, []), (0x1e000023, calendar)));
        Assert.Null(item.Html);
        Assert.Equal(calendar, item.Calendar.ToArray());
    }

    [Fact]
    public void PreviewAndDetachedMetadataDoNotBecomeTheBody()
    {
        var item = Read(Record((0x1f000027, Encoding.Unicode.GetBytes("snippet")),
            (0x0d000021, [1, 0, 0, 0, 10, 0, .. "text/plain"u8])));
        Assert.Equal("snippet", item.Preview);
        Assert.Equal(1, item.AttachmentCount);
        Assert.Null(item.Html);
        Assert.True(item.Calendar.IsEmpty);
        Assert.True(item.MimePayload.IsEmpty);
    }

    [Fact]
    public void OpensNativePlainTextAndPreservesOriginalBytes()
    {
        var bytes = "From: a@example.invalid\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nПривет"u8.ToArray();
        var item = Read(Block("crSM", bytes));
        Assert.Equal(Olk15Kind.MessageSource, item.Kind);
        Assert.Equal(bytes, item.MimePayload.ToArray());
        using var message = item.OpenMessage();
        Assert.Equal("Привет", message.TextBody);
        Assert.Throws<InvalidOperationException>(() => item.OpenAttachment());
    }

    [Fact]
    public void RejectsUnclosedMultipartUnlessRecoveryIsRequested()
    {
        var bytes = "From: a@example.invalid\r\nContent-Type: multipart/mixed; boundary=example\r\n\r\n--example\r\nContent-Type: text/plain\r\n\r\nhello\r\n"u8.ToArray();
        var item = Read(Block("crSM", bytes));
        Assert.Throws<InvalidDataException>(() => item.OpenMessage());
        using var report = item.RestoreMessage();
        Assert.Equal(Olk15RecoveryStatus.MissingBoundary, report.Status);
        Assert.Empty(report.SuspectParts);
        using var recovery = item.OpenMessage(requireClosingBoundary: false);
        using var complete = Read(Block("crSM", [.. bytes, .. "--example--\r\n"u8])).OpenMessage();
        Assert.Equal("hello", complete.TextBody?.TrimEnd());
        Assert.Equal("hello", recovery.TextBody?.TrimEnd());
    }

    private static byte[] ShiftedSource(byte[] data, int shift, bool closing = true,
        int firstLine = 5, int? secondShift = null)
    {
        var lines = Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks).Split("\r\n");
        var prefix = "Subject: sample\rContent-Type: multipart/mixed; boundary=outer\r\r--outer\r" +
            "Content-Type: message/rfc822\r\rSubject: embedded\rContent-Type: multipart/mixed; boundary=inner\r\r" +
            "--inner\rContent-Type: application/octet-stream\rContent-Transfer-Encoding: base64\r\r" +
            string.Join("\r", lines.Take(firstLine)) + "\r" + lines[firstLine][..20];
        var tail = Encoding.ASCII.GetBytes(lines[firstLine][20..] + "\r\n" + string.Join("\r\n", lines.Skip(firstLine + 1)) +
            "\r\n--inner--\r\n" + (closing ? "--outer--\r\n" : ""));
        for (int i = 0; i < tail.Length; i++)
        {
            if (i == 3 * 78 && secondShift.HasValue) shift = secondShift.Value;
            tail[i] = (byte)((tail[i] << shift) | (i + 1 == tail.Length ? 0 : tail[i + 1] >> (8 - shift)));
        }
        return [.. Encoding.ASCII.GetBytes(prefix), .. tail];
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    public void RestoresShiftedNestedFramingAndChecksReplacement(int shift)
    {
        var data = new byte[1200];
        new Random(42).NextBytes(data);
        var bytes = ShiftedSource(data, shift);
        var item = Read(Block("crSM", bytes));
        Assert.Throws<InvalidDataException>(() => item.OpenMessage());
        using var result = item.RestoreMessage();
        Assert.Equal(Olk15RecoveryStatus.Realigned, result.Status);
        var part = Assert.Single(result.SuspectParts);
        var different = data.ToArray();
        different[10] ^= 1;
        Assert.False(result.TryReplace(part, different));
        different = data.ToArray();
        different[5 * 57 + 45] ^= 1; // Same line as the shift, outside the damaged region.
        Assert.False(result.TryReplace(part, different));
        Assert.False(result.TryReplace(part, data[..^1]));
        Assert.True(result.TryReplace(part, data, "sample.bin"));
        Assert.Empty(result.SuspectParts);
        Assert.False(result.TryReplace(part, data));
        Assert.Equal(bytes, item.MimePayload.ToArray());

        using var output = new MemoryStream();
        result.Message.WriteTo(output);
        using var reopened = Read(Block("crSM", output.ToArray())).OpenMessage();
        var outer = Assert.IsAssignableFrom<Multipart>(reopened.Body);
        var embedded = Assert.IsType<MessagePart>(Assert.Single(outer));
        var inner = Assert.IsAssignableFrom<Multipart>(embedded.Message!.Body);
        var restored = Assert.IsType<MimePart>(Assert.Single(inner));
        Assert.Equal("sample.bin", restored.FileName);
        using var decoded = new MemoryStream();
        restored.Content!.DecodeTo(decoded);
        Assert.Equal(data, decoded.ToArray());
    }

    [Fact]
    public void RejectsRemovedPartsAndKeepsRecoveryAttemptsIndependent()
    {
        var data = new byte[1200];
        new Random(42).NextBytes(data);
        var item = Read(Block("crSM", ShiftedSource(data, 2)));
        using var first = item.RestoreMessage();
        using var second = item.RestoreMessage();
        var removed = Assert.Single(first.SuspectParts);
        var current = Assert.Single(second.SuspectParts);
        var outer = Assert.IsAssignableFrom<Multipart>(first.Message.Body);
        using var detached = outer[0];
        outer.RemoveAt(0);

        Assert.Equal(ReplacementStatus.UnknownPart, first.Replace(removed, data));
        Assert.False(first.TryReplace(removed, data));
        Assert.Equal(ReplacementStatus.UnknownPart, second.Replace(removed, data));
        Assert.Equal(ReplacementStatus.ContentMismatch, second.Replace(current, data[..^1]));
        Assert.Equal(ReplacementStatus.Replaced, second.Replace(current, data));
        Assert.Equal(ReplacementStatus.UnknownPart, second.Replace(current, data));
    }

    [Theory]
    [InlineData(9, ReplacementStatus.InsufficientEvidence)]
    [InlineData(20, ReplacementStatus.Replaced)]
    public void RequiresEnoughMatchingLinesAcrossTwoShifts(int lines, ReplacementStatus expected)
    {
        var data = new byte[lines * 57];
        new Random(42).NextBytes(data);
        var source = ShiftedSource(data, 2, firstLine: 3, secondShift: 6);
        using var result = Read(Block("crSM", source)).RestoreMessage();
        var part = Assert.Single(result.SuspectParts);
        var previous = part.Content;
        Assert.Equal(expected, result.Replace(part, data));
        if (expected == ReplacementStatus.InsufficientEvidence)
        {
            var alternative = data.ToArray();
            alternative[3 * 57 + 15] ^= 1; // Only the uncertain bytes differ.
            Assert.Equal(ReplacementStatus.InsufficientEvidence, result.Replace(part, alternative));
            Assert.Same(previous, part.Content);
            Assert.Same(part, Assert.Single(result.SuspectParts));
        }
    }

    [Fact]
    public void DoesNotInventAMissingTerminator()
    {
        var data = new byte[1200];
        new Random(42).NextBytes(data);
        using var result = Read(Block("crSM", ShiftedSource(data, 2, false))).RestoreMessage();
        Assert.Equal(Olk15RecoveryStatus.MissingBoundary, result.Status);
        Assert.Empty(result.SuspectParts);
    }

    [Fact]
    public void LeavesCompleteMultipartUnchanged()
    {
        var data = new byte[1200];
        new Random(42).NextBytes(data);
        using var result = Read(Block("crSM", ShiftedSource(data, 0))).RestoreMessage();
        Assert.Equal(Olk15RecoveryStatus.Unchanged, result.Status);
        Assert.Empty(result.SuspectParts);
    }

    [Fact]
    public void ClassicMacLineEndingsAreParsedWithoutChangingPayload()
    {
        var bytes = "From: a@example.invalid\rContent-Type: multipart/alternative; boundary=example\r\r--example\rContent-Type: text/plain\r\rhello\r--example--\r"u8.ToArray();
        var item = Read(Block("crSM", bytes));
        using var message = item.OpenMessage();
        Assert.Equal("hello", message.TextBody?.TrimEnd());
        Assert.Equal(bytes, item.MimePayload.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClassicMacMessagePreservesBinaryBodies(bool nested)
    {
        byte[] binary = [10, 0, 13, 1, 13, 10, 255, 13];
        string prefix = nested
            ? "Content-Type: multipart/mixed; boundary=outer\r\r--outer\r" +
              "Content-Type: multipart/related; boundary=inner\r\r--inner\r"
            : "";
        string suffix = nested ? "\r--inner--\r--outer--\r" : "";
        byte[] bytes = [.. "Subject: test\r"u8, .. Encoding.ASCII.GetBytes(prefix),
            .. "Content-Type: application/octet-stream\rContent-Transfer-Encoding: binary\r\r"u8,
            .. binary, .. Encoding.ASCII.GetBytes(suffix)];
        var item = Read(Block("crSM", bytes));
        using var message = item.OpenMessage();
        using var decoded = new MemoryStream();
        var part = Assert.IsType<MimePart>(Assert.Single(message.BodyParts));
        part.Content!.DecodeTo(decoded);
        Assert.Equal(binary, decoded.ToArray());
        Assert.Equal(bytes, item.MimePayload.ToArray());
    }

    [Theory]
    [InlineData("X-Test: a\r--abc--\r\n", "--abc\r\nContent-Type: text/plain\r\n\r\ntest")]
    [InlineData("", "--abc--\r\n")]
    [InlineData("", "--abc\r\nContent-Type: text/plain\r\n\r\ntest\r--abc--\r\n")]
    public void RejectsMisplacedClosingDelimiter(string header, string body)
    {
        var bytes = Encoding.ASCII.GetBytes("Subject: test\r\n" + header +
            "Content-Type: multipart/mixed; boundary=abc\r\n\r\n" + body);
        var item = Read(Block("crSM", bytes));
        Assert.Throws<InvalidDataException>(() => item.OpenMessage());
        using var recovery = item.OpenMessage(requireClosingBoundary: false);
        Assert.IsType<Multipart>(recovery.Body);
    }

    [Fact]
    public void RejectsExcessiveMimePartCount()
    {
        var body = new StringBuilder("Subject: test\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n");
        for (int i = 0; i < 4096; i++)
            body.Append("--b\r\nContent-Type: text/plain\r\n\r\nx\r\n");
        body.Append("--b--\r\n");
        var item = Read(Block("crSM", Encoding.ASCII.GetBytes(body.ToString())));
        Assert.Throws<InvalidDataException>(() => item.OpenMessage(requireClosingBoundary: false));
    }

    [Fact]
    public void RejectsExcessiveMimeNesting()
    {
        var body = new StringBuilder();
        for (int i = 0; i < 33; i++)
            body.Append($"Content-Type: multipart/mixed; boundary=b{i}\r\n\r\n--b{i}\r\n");
        body.Append("Content-Type: text/plain\r\n\r\nx");
        for (int i = 32; i >= 0; i--) body.Append($"\r\n--b{i}--");
        var item = Read(Block("cttA", Encoding.ASCII.GetBytes(body.ToString())));
        Assert.Throws<InvalidDataException>(() => item.OpenAttachment());
    }

    [Fact]
    public void DoesNotNormalizeBinaryAttachmentBytes()
    {
        byte[] binary = [0, 13, 1, 13, 10, 255];
        var item = Read(Block("cttA", [.. "Content-Type: application/octet-stream; name=base64\rContent-Transfer-Encoding: binary\r\r"u8, .. binary]));
        using var part = item.OpenAttachment();
        using var decoded = new MemoryStream();
        Assert.IsType<MimePart>(part).Content!.DecodeTo(decoded);
        Assert.Equal(binary, decoded.ToArray());
    }

    [Fact]
    public void DecodesAttachmentAfterInputIsClosed()
    {
        var bytes = "Content-Type: application/octet-stream\r\nContent-Transfer-Encoding: base64\r\n\r\nYWJj"u8.ToArray();
        var item = Read(Block("cttA", bytes));
        using var entity = item.OpenAttachment();
        using var decoded = new MemoryStream();
        Assert.IsType<MimePart>(entity).Content!.DecodeTo(decoded);
        Assert.Equal("abc"u8.ToArray(), decoded.ToArray());
        Assert.Equal(bytes, item.MimePayload.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(40)]
    [InlineData(44)]
    [InlineData(48)]
    [InlineData(56)]
    public void RejectsInvalidDirectoryAndLengths(int offset)
    {
        var bytes = Record((0x1f000001, [65, 0]));
        bytes.AsSpan(offset, 4).Fill(255);
        Assert.Throws<InvalidDataException>(() => Read(bytes));
    }

    [Fact]
    public void RejectsAmbiguousOrBrokenFields()
    {
        Assert.Throws<InvalidDataException>(() => Read(Record((0x1f000001, []), (0x1f000001, []))));
        Assert.Throws<InvalidDataException>(() => Read(Record((0x1f000001, [1]))));
        Assert.Throws<InvalidDataException>(() => Read(Record((0x0d000021, [1, 0, 0, 0, 2, 0, 1]))));
        Assert.Throws<InvalidDataException>(() => Read(Record((0x1e000023, "BEGIN:VCALENDAR"u8.ToArray()))));
        Assert.Throws<InvalidDataException>(() => Read(Block("nope", [1])));
        Assert.Throws<InvalidDataException>(() => Read(Block("crSM", [])));
        Assert.Throws<InvalidDataException>(() => Read(new byte[39]));
    }

    [Fact]
    public void BoundsNonSeekableStreamAndLeavesItOpen()
    {
        using var stream = new NonSeekable(Record((0x1f000001, [65, 0])));
        Assert.Throws<InvalidDataException>(() => Olk15Item.Read(stream, 20));
        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsyncHonorsPositionLimitAndStreamOwnership(bool seekable)
    {
        byte[] record = Record((0x1f000001, Encoding.Unicode.GetBytes("Test")));
        byte[] bytes = [0, .. record];
        using MemoryStream source = seekable ? new MemoryStream(bytes) : new NonSeekable(bytes);
        source.Position = 1;
        var item = await Olk15Item.ReadAsync(source, record.Length, CancellationToken.None);
        Assert.Equal("Test", item.Subject);
        Assert.True(source.CanRead);

        source.Position = 1;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Olk15Item.ReadAsync(source, record.Length - 1, CancellationToken.None));
        Assert.True(source.CanRead);
    }

    [Fact]
    public async Task ReadAsyncHonorsCancellationBeforeReading()
    {
        using var source = new MemoryStream(Record());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Olk15Item.ReadAsync(source, cancellationToken: new CancellationToken(true)));
        Assert.Equal(0, source.Position);
    }

    [Fact]
    public async Task ReadAsyncStopsBetweenBlocks()
    {
        using var cancellation = new CancellationTokenSource();
        using var source = new NonSeekable(Record(), cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Olk15Item.ReadAsync(source, cancellationToken: cancellation.Token));
        Assert.Equal(1, source.Position);
        Assert.True(source.CanRead);
    }

    private sealed class NonSeekable(byte[] data, CancellationTokenSource? cancelAfterRead = null) : MemoryStream(data)
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (cancelAfterRead == null) return base.ReadAsync(buffer, cancellationToken);
            int read = Read(buffer.Span[..1]);
            cancelAfterRead.Cancel();
            return ValueTask.FromResult(read);
        }
    }
}
