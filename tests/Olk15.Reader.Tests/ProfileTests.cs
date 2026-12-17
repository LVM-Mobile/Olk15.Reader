using Microsoft.Data.Sqlite;
using Olk15.Profile;
using Xunit;

namespace Olk15.Reader.Tests;

public class ProfileTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private string Catalog => Path.Combine(root.FullName, "Outlook #1.sqlite");

    private SqliteConnection Create(string journal = "delete")
    {
        var db = new SqliteConnection($"Data Source={Catalog};Pooling=False");
        db.Open();
        Execute(db, "PRAGMA journal_mode=" + journal);
        Execute(db, """
            CREATE TABLE Mail(Record_RecordID INTEGER PRIMARY KEY, Record_AccountUID INTEGER,
                Record_FolderID INTEGER, PathToDataFile TEXT, Message_MessageID TEXT, Message_HasAttachment INTEGER);
            CREATE TABLE Folders(Record_RecordID INTEGER PRIMARY KEY, Record_AccountUID INTEGER, Folder_ParentID INTEGER);
            CREATE TABLE Blocks(BlockID BLOB PRIMARY KEY, BlockTag INTEGER, PathToDataFile TEXT);
            CREATE TABLE Mail_OwnedBlocks(Record_RecordID INTEGER, BlockID BLOB, BlockTag INTEGER);
            INSERT INTO Folders VALUES (10,1,-2),(11,1,10),(22,2,22);
            INSERT INTO Mail VALUES (42,1,11,'Messages/42.olk15Message','id@test',1);
            INSERT INTO Blocks VALUES (x'01',0x4D537263,'Message%20Sources/42.olk15MsgSource'),
                (x'02',0x41747463,'Message%20Attachments/42.olk15MsgAttachment');
            INSERT INTO Mail_OwnedBlocks VALUES (42,x'01',0x4D537263),(42,x'02',0x41747463);
            """);
        return db;
    }

    private static void Execute(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void IsolatesOwnersAndDetectsCycles()
    {
        using (var db = Create())
            Execute(db, """
                INSERT INTO Mail VALUES (43,2,22,NULL,'id@test',1),(44,NULL,NULL,NULL,NULL,NULL);
                INSERT INTO Mail_OwnedBlocks VALUES (43,x'02',0x41747463);
                INSERT INTO Blocks VALUES (x'03',0x41747463,'orphan');
                """);
        var summary = ProfileCatalog.Probe(Catalog);
        Assert.Equal(3, summary.Accounts.Count);
        Assert.Equal(1, summary.UnlinkedToMail);
        Assert.Equal(3, summary.OwnershipLinks);
        var first = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        Assert.Equal(new long[] { 10, 11 }, first.FolderChain);
        Assert.True(first.Ambiguous);
        Assert.Equal(0, first.DetachedParts);
        var second = Assert.Single(ProfileCatalog.Read(Catalog, 2));
        Assert.Null(second.FolderChain);
        Assert.True(second.Ambiguous);
        Assert.Empty(ProfileCatalog.Read(Catalog, 3));
        Assert.Throws<OperationCanceledException>(() => ProfileCatalog.Probe(Catalog, new(true)));
    }

    [Fact]
    public async Task RefusesIncompleteWalAndRollbackJournal()
    {
        if (!OperatingSystem.IsMacOS()) return;
        Create().Dispose();
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
        {
            File.WriteAllText(Catalog + suffix, "unchanged");
            await Assert.ThrowsAsync<InvalidDataException>(() => MacCatalogCapture.CreateAsync(Catalog));
            Assert.Equal("unchanged", File.ReadAllText(Catalog + suffix));
            File.Delete(Catalog + suffix);
        }
    }

    [Fact]
    public async Task CapturesCommittedWalOnly()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("OLK15_TEST_MAC_CAPTURE") != "1") return;
        using var writer = Create("wal");
        Execute(writer, "BEGIN; INSERT INTO Mail VALUES (44,1,11,NULL,NULL,NULL)");
        var before = File.ReadAllBytes(Catalog);
        var wal = File.ReadAllBytes(Catalog + "-wal");
        Assert.NotEmpty(wal);
        Assert.Throws<InvalidDataException>(() => ProfileCatalog.Probe(Catalog));
        string path;
        using (var capture = await MacCatalogCapture.CreateAsync(Catalog))
        {
            path = capture.DatabasePath;
            Assert.Single(ProfileCatalog.Read(path, 1));
            Execute(writer, "COMMIT");
            Assert.Single(ProfileCatalog.Read(path, 1));
        }
        Assert.False(File.Exists(path));
        using var next = await MacCatalogCapture.CreateAsync(Catalog);
        Assert.Equal(2, ProfileCatalog.Read(next.DatabasePath, 1).Count());
        Assert.Equal(before, File.ReadAllBytes(Catalog));
        Assert.True(File.ReadAllBytes(Catalog + "-wal").AsSpan().StartsWith(wal));
    }

    private const string Headers = "Message-ID: <id@test>\r\nFrom: a@test\r\nTo: b@test\r\nDate: Tue, 1 Jan 2019 00:00:00 +0000\r\n";
    private const string Body = "Content-Type: text/plain\r\n\r\nHello";
    private const string Attachment = "Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=test.bin; size=3\r\nContent-Transfer-Encoding: base64\r\n\r\nYWJj";

    private void Save(string relative, string? tag, byte[] payload)
    {
        string path = Path.Combine(root.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] header = new byte[40];
        header[0] = 0xd0;
        header[1] = 0x0d;
        header[4] = 1;
        header[5] = 0x7f;
        header[8] = tag == null ? (byte)1 : (byte)2;
        header[12] = tag == null ? (byte)42 : (byte)3;
        if (tag == null) header[16] = 3;
        else System.Text.Encoding.ASCII.GetBytes(tag).CopyTo(header, 32);
        File.WriteAllBytes(path, [.. header, .. payload]);
    }

    private void Files(string body = Body, string attachment = Attachment)
    {
        Save("Messages/42.olk15Message", null,
            [1,0,0,0, 20,0,0,0, 7,0,0,0, 33,0,0,13, 7,0,0,0, 1,0,0,0, 1,0,1]);
        Save("Message Sources/42.olk15MsgSource", "crSM", System.Text.Encoding.ASCII.GetBytes(Headers + body));
        Save("Message Attachments/42.olk15MsgAttachment", "cttA", System.Text.Encoding.ASCII.GetBytes(attachment));
    }

    [Fact]
    public void MissingCacheDoesNotHideLinkedSourceAndAttachment()
    {
        Create().Dispose();
        Files();
        File.Delete(Path.Combine(root.FullName, "Messages/42.olk15Message"));
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        var files = ProfileRecovery.InspectFiles(root.FullName, record).ToArray();
        Assert.Equal(3, files.Length);
        Assert.Equal(RecoveryIssue.MissingFile, files.Single(f => f.Kind == Olk15Kind.Message).Issue);
        Assert.Equal(RecoveryIssue.None, files.Single(f => f.Kind == Olk15Kind.MessageSource).Issue);
        var attachment = files.Single(f => f.Kind == Olk15Kind.Attachment);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abc"u8)), attachment.Sha256);
        Assert.True(ProfileRecovery.ReadOffline(root.FullName, record, true).Mime.IsEmpty);
    }

    [Fact]
    public void RejectsLinkedDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        Create().Dispose();
        Files();
        string path = Path.Combine(root.FullName, "Messages");
        Directory.Move(path, path + "-moved");
        Directory.CreateSymbolicLink(path, path + "-moved");
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        Assert.Equal(RecoveryIssue.UnsafePath, ProfileRecovery.ReadOffline(root.FullName, record).Issue);
    }

    [Fact]
    public void ExplicitEmptyListCanReleaseNativeText()
    {
        using (var db = Create())
            Execute(db, "DELETE FROM Mail_OwnedBlocks WHERE BlockID=x'02'; UPDATE Mail SET Message_HasAttachment=0");
        Files();
        Save("Messages/42.olk15Message", null,
            [1,0,0,0, 20,0,0,0, 4,0,0,0, 33,0,0,13, 4,0,0,0, 0,0,0,0]);
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        var result = ProfileRecovery.ReadOffline(root.FullName, record);
        Assert.Equal(0, result.ExpectedParts);
        Assert.Equal(RecoveryIssue.None, result.Issue);
        Assert.False(result.Reconstructed);
        Assert.Equal(System.Text.Encoding.ASCII.GetBytes(Headers + Body), result.Mime.ToArray());
    }

    [Fact]
    public void RebuildsAndChecksRevision()
    {
        Create().Dispose();
        Files();
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        Assert.Equal(RecoveryIssue.ReconstructionRequired, ProfileRecovery.ReadOffline(root.FullName, record).Issue);
        var first = ProfileRecovery.ReadOffline(root.FullName, record, true);
        Assert.Equal(RecoveryIssue.None, first.Issue);
        Assert.True(first.Reconstructed);
        var second = ProfileRecovery.ReadOffline(root.FullName, record, true, first.Revision);
        Assert.Equal(first.OutputSha256, second.OutputSha256);
        using var message = MimeKit.MimeMessage.Load(new MemoryStream(first.Mime.ToArray()));
        var part = Assert.IsType<MimeKit.MimePart>(Assert.Single(message.Attachments));
        using var data = new MemoryStream();
        part.Content!.DecodeTo(data);
        Assert.Equal("abc"u8.ToArray(), data.ToArray());
        Files(attachment: Attachment.Replace("YWJj", "eHl6"));
        var changed = ProfileRecovery.ReadOffline(root.FullName, record, true, first.Revision);
        Assert.Equal(RecoveryIssue.Changed, changed.Issue);
        Assert.True(changed.Mime.IsEmpty);
    }

    [Fact]
    public void NativeBytesRemainExactAndDuplicatesAreBlocked()
    {
        const string mixed = "Content-Type: multipart/mixed; boundary=z\r\n\r\n--z\r\n" + Body +
            "\r\n--z\r\n" + Attachment + "\r\n--z--\r\n";
        Files(mixed);
        using (var db = Create()) Execute(db, "DELETE FROM Mail_OwnedBlocks WHERE BlockID=x'02'");
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        var result = ProfileRecovery.ReadOffline(root.FullName, record);
        Assert.Equal(RecoveryIssue.None, result.Issue);
        Assert.Equal(System.Text.Encoding.ASCII.GetBytes(Headers + mixed), result.Mime.ToArray());
        using (var db = new SqliteConnection($"Data Source={Catalog};Pooling=False"))
        {
            db.Open();
            Execute(db, "INSERT INTO Mail_OwnedBlocks VALUES (42,x'02',0x41747463)");
        }
        record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        Assert.Equal(RecoveryIssue.Ambiguous, ProfileRecovery.ReadOffline(root.FullName, record, true).Issue);
    }

    [Theory]
    [InlineData("UPDATE Blocks SET PathToDataFile='Message%20Attachments/%2e%2e/a.olk15MsgAttachment' WHERE BlockID=x'02'",RecoveryIssue.UnsafePath)]
    [InlineData("DELETE FROM Mail_OwnedBlocks WHERE BlockID=x'02'",RecoveryIssue.MissingPart)]
    [InlineData("DELETE FROM Mail_OwnedBlocks WHERE BlockID=x'01'",RecoveryIssue.NoSource)]
    [InlineData("UPDATE Mail SET Message_MessageID='wrong@test'",RecoveryIssue.IdentityMismatch)]
    [InlineData("UPDATE Mail SET PathToDataFile='Messages/missing.olk15Message'",RecoveryIssue.MissingFile)]
    public void WithholdsUnsafeOutput(string sql, RecoveryIssue expected)
    {
        using (var db = Create()) Execute(db, sql);
        Files();
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        var result = ProfileRecovery.ReadOffline(root.FullName, record, true);
        Assert.Equal(expected, result.Issue);
        Assert.True(result.Mime.IsEmpty);
    }

    [Fact]
    public void DoesNotRebuildSignedContent()
    {
        Create().Dispose();
        Files("DKIM-Signature: v=1; a=rsa-sha256; b=example\r\n" + Body);
        var result = ProfileRecovery.ReadOffline(root.FullName, Assert.Single(ProfileCatalog.Read(Catalog, 1)), true);
        Assert.Equal(RecoveryIssue.ProtectedContent, result.Issue);
        Assert.True(result.Mime.IsEmpty);
    }

    [Fact]
    public void UnknownCountsAndBadEncodingAreNotReady()
    {
        Create().Dispose();
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        Files(attachment: Attachment.Replace("YWJj", "YW??"));
        Assert.Equal(RecoveryIssue.InvalidData, ProfileRecovery.ReadOffline(root.FullName, record, true).Issue);
        Files();
        Save("Messages/42.olk15Message", null, [0,0,0,0,12,0,0,0,0,0,0,0]);
        Assert.Equal(RecoveryIssue.UnknownExpectation, ProfileRecovery.ReadOffline(root.FullName, record, true).Issue);
    }

    public void Dispose() => root.Delete(true);
}
