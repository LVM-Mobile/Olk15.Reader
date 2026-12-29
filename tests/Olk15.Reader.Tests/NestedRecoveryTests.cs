using Xunit;

namespace Olk15.Reader.Tests;

public class NestedRecoveryTests
{
    [Fact]
    public void NestedTrialChecksRevisionWithoutPublishingCandidate()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            dir.CreateSubdirectory("Messages");
            dir.CreateSubdirectory("Message Sources");
            const string path = "Message Sources/1.olk15MsgSource";
            const string date = "Date: Tue, 1 Jan 2019 00:00:00 +0000\r";
            const string source = "Message-ID: <outer@test>\r" + date +
                "Content-Type: multipart/mixed; boundary=z\r\r--z\rContent-Type: text/plain\r\rParent\r" +
                "--z\rContent-Type: message/rfc822\rContent-Disposition: attachment\r\r" +
                "Message-ID: <attached@test>\r" + date + "Content-Type: text/plain\r\rChild\r--z--\r";
            byte[] header = new byte[40];
            new byte[] { 0xd0, 0x0d, 0, 0, 1, 0x7f, 0, 0, 2, 0, 0, 0, 3 }.CopyTo(header, 0);
            "crSM"u8.CopyTo(header.AsSpan(32));
            void Write(string data) => File.WriteAllBytes(Path.Combine(dir.FullName, path),
                [..header, ..System.Text.Encoding.ASCII.GetBytes(data)]);
            Write(source);
            var record = new Olk15.Profile.ProfileRecord(1, 1, 1, "Messages/1.olk15Message",
                "outer@test", true, [1]) { NativeSources = 1, PartiallyDownloaded = false };
            record.Files.Add((Olk15.Reader.Olk15Kind.MessageSource, path, Convert.ToHexString(header.AsSpan(12, 20))));
            Olk15.Profile.RecoveryResult Read(string? revision, bool trial) =>
                Olk15.Profile.ProfileRecovery.Recover(dir.FullName, record, true, revision, default,
                    File.OpenRead, live: true, nestedTrial: trial);
            var original = Read(null, false);
            Assert.True(original.StructureReason == "Native/NestedMessage" && original.Revision != null &&
                original.Mime.IsEmpty && original.OutputSha256 == null);
            var candidate = Read(original.Revision, true);
            Assert.True(candidate.Issue == Olk15.Profile.RecoveryIssue.None && candidate.EmbeddedParts == 1);
            Assert.True(candidate.Mime.Span.SequenceEqual(System.Text.Encoding.ASCII.GetBytes(source.Replace("\r", "\r\n"))));
            Write(source.Replace("Child", "Changed"));
            Assert.True(Read(original.Revision, true).Issue == Olk15.Profile.RecoveryIssue.Changed);
            record.Ambiguous = true;
            Assert.True(Read(null, true).Issue == Olk15.Profile.RecoveryIssue.Ambiguous);
        }
        finally { dir.Delete(recursive: true); }
    }
}
