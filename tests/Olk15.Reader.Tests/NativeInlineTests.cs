using System.Text;
using MimeKit;
using Olk15.Profile;
using Xunit;

namespace Olk15.Reader.Tests;

public class NativeInlineTests
{
    [Theory]
    [InlineData("first=20line\rsecond=20line", "first line\nsecond line", ContentEncoding.Base64)]
    [InlineData("first=20=\rline", "first line", ContentEncoding.QuotedPrintable)]
    public void ReconstructsOnlyWhenResourceBytesChange(string content, string decoded, ContentEncoding encoding)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            dir.CreateSubdirectory("Messages");
            dir.CreateSubdirectory("Message Sources");
            const string path = "Message Sources/1.olk15MsgSource";
            const string headers = "Message-ID: <native@test>\rDate: Tue, 1 Jan 2019 00:00:00 +0000\r" +
                "Subject: Test\rMIME-Version: 1.0\rContent-Type: multipart/alternative; boundary=z\r\r";
            string source = headers + "--z\rContent-Type: text/plain\r\rPlain\r" +
                "--z\rContent-Type: text/html\rContent-ID: <html@test>\r" +
                "Content-Transfer-Encoding: quoted-printable\r\r" + content + "\r--z--\r";
            byte[] header = new byte[40];
            new byte[] { 0xd0, 0x0d, 0, 0, 1, 0x7f, 0, 0, 2, 0, 0, 0, 3 }.CopyTo(header, 0);
            "crSM"u8.CopyTo(header.AsSpan(32));
            void Write(string data) => File.WriteAllBytes(Path.Combine(dir.FullName, path),
                [..header, ..Encoding.ASCII.GetBytes(data)]);
            Write(source);
            var record = new ProfileRecord(1, 1, 1, "Messages/1.olk15Message",
                "native@test", true, [1]) { NativeSources = 1, PartiallyDownloaded = false };
            record.Files.Add((Olk15Kind.MessageSource, path, Convert.ToHexString(header.AsSpan(12, 20))));
            RecoveryResult Read(bool reconstruct = true) => ProfileRecovery.Recover(dir.FullName, record,
                reconstruct, null, default, File.OpenRead, live: true);
            Assert.Equal(RecoveryIssue.ReconstructionRequired, Read(false).Issue);
            var result = Read();
            Assert.Equal(RecoveryIssue.None, result.Issue);
            Assert.True(result.Reconstructed);
            Assert.Equal(result.OutputSha256, Read().OutputSha256);
            using var message = MimeMessage.Load(new MemoryStream(result.Mime.ToArray()));
            var html = Assert.IsType<TextPart>(((Multipart)message.Body!)[1]);
            Assert.Equal("html@test", html.ContentId);
            Assert.Equal(encoding, html.ContentTransferEncoding);
            using var stream = html.Content!.Open();
            using var reader = new StreamReader(stream);
            Assert.Equal(decoded, reader.ReadToEnd());
            if (encoding == ContentEncoding.Base64)
            {
                Write(source.Replace("Content-ID:", "Content-Disposition: attachment; filename=page.html\rContent-ID:"));
                var attachment = Read();
                Assert.Equal(RecoveryIssue.Changed, attachment.Issue);
                Assert.True(attachment.Mime.IsEmpty);
            }
            Write("DKIM-Signature: v=1; b=test\r" + source);
            var protectedResult = Read();
            Assert.Equal(RecoveryIssue.ProtectedContent, protectedResult.Issue);
            Assert.True(protectedResult.Mime.IsEmpty);
        }
        finally { dir.Delete(true); }
    }
}
