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
    public void PartialInventoryRetainsGlobalOwnershipChecks()
    {
        using (var db = Create())
            Execute(db, """
                INSERT INTO Mail VALUES (43,2,22,NULL,'other@test',1),
                    (44,1,11,'Messages/44.olk15Message','cached@test',0),
                    (45,1,11,'Messages/45.olk15Message','absent@test',0);
                INSERT INTO Mail_OwnedBlocks VALUES (43,x'02',0x41747463);
                """);
        var selected = ProfileCatalog.ReadAvailable(Catalog, 1, new HashSet<string> { "Messages/44.olk15Message" }).ToList();
        Assert.Equal(new long[] { 42, 44 }, selected.Select(r => r.RecordId));
        Assert.True(selected[0].Ambiguous);
        Assert.False(selected[1].Ambiguous);
        Assert.Equal(3, ProfileCatalog.Read(Catalog, 1).Count());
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

    private void Save(string relative, string? tag, byte[] payload, byte blockSuffix = 0)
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
        header[16] = tag == null ? (byte)3 : blockSuffix;
        if (tag != null) System.Text.Encoding.ASCII.GetBytes(tag).CopyTo(header, 32);
        File.WriteAllBytes(path, [.. header, .. payload]);
    }

    private void Files(string body = Body, string attachment = Attachment)
    {
        Save("Messages/42.olk15Message", null,
            [1, 0, 0, 0, 20, 0, 0, 0, 7, 0, 0, 0, 33, 0, 0, 13, 7, 0, 0, 0, 1, 0, 0, 0, 1, 0, 1]);
        Save("Message Sources/42.olk15MsgSource", "crSM", System.Text.Encoding.ASCII.GetBytes(Headers + body));
        Save("Message Attachments/42.olk15MsgAttachment", "cttA", System.Text.Encoding.ASCII.GetBytes(attachment));
    }

    private ProfileRecord CacheOnly(string extra = "", string html = "<html>Тест</html>", bool file = false,
        string? calendar = null, bool catalogOnly = false, string mime = "text/html", bool secondFile = false)
    {
        Files();
        using (var db = Create())
        {
            Execute(db, """
                ALTER TABLE Mail ADD COLUMN Message_TimeSent INTEGER DEFAULT 1546300800;
                ALTER TABLE Mail ADD COLUMN Message_PartiallyDownloaded INTEGER DEFAULT 0;
                DELETE FROM Mail_OwnedBlocks WHERE BlockID=x'01';
                """);
            if (!file) Execute(db, "DELETE FROM Mail_OwnedBlocks; UPDATE Mail SET Message_HasAttachment=0");
            else foreach (string t in new[] { "Blocks", "Mail_OwnedBlocks" })
                Execute(db, $"UPDATE {t} SET BlockID=x'0300000000000000000000000000000000000000' WHERE BlockID=x'02'");
            if (secondFile) Execute(db, """
                INSERT INTO Blocks VALUES (x'0300000004000000000000000000000000000000',0x41747463,'Message Attachments/43.olk15MsgAttachment');
                INSERT INTO Mail_OwnedBlocks VALUES (42,x'0300000004000000000000000000000000000000',0x41747463);
                """);
        }
        var fields = new List<(int Key, byte[] Value)>
        {
            (0x1e000002,"id@test"u8.ToArray()),
            (0x1f00001e,System.Text.Encoding.Unicode.GetBytes(html)),
            (0x1e000004,System.Text.Encoding.ASCII.GetBytes((Headers+"Subject: Test\r\nContent-Type: "+mime+"\r\n"+extra).ReplaceLineEndings("\r")))
        };
        if (catalogOnly)
        {
            fields.RemoveAll(x => x.Key == 0x1e000004);
            fields.Add((0x1f000001, System.Text.Encoding.Unicode.GetBytes("Test")));
            using var db = new SqliteConnection($"Data Source={Catalog};Pooling=False");
            db.Open();
            Execute(db, """
                ALTER TABLE Mail ADD COLUMN Message_SenderAddressList TEXT DEFAULT 'from@example.org';
                ALTER TABLE Mail ADD COLUMN Message_ToRecipientAddressList TEXT DEFAULT 'one@example.org; two@example.org';
                ALTER TABLE Mail ADD COLUMN Message_CCRecipientAddressList TEXT DEFAULT 'copy@example.org';
                ALTER TABLE Mail ADD COLUMN Message_Hidden INTEGER DEFAULT 0;
                ALTER TABLE Mail ADD COLUMN Message_IsOutgoingMessage INTEGER DEFAULT 0;
                ALTER TABLE Mail ADD COLUMN Message_Size INTEGER DEFAULT 100;
                """);
            if (calendar != null)
            {
                Execute(db, "INSERT INTO Mail_OwnedBlocks VALUES (42,x'01',0x4D537263)");
                File.Delete(Path.Combine(root.FullName, "Message Sources/42.olk15MsgSource"));
            }
        }
        if (calendar != null) fields.Add((0x1e000023, System.Text.Encoding.UTF8.GetBytes(calendar)));
        if (secondFile) fields.Add((0x0d000021, [2, 0, 0, 0, 1, 0, 1, 0, 1, 2]));
        else if (file) fields.Add((0x0d000021, [1, 0, 0, 0, 1, 0, 1]));
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(fields.Count);
        writer.Write(12 + 8 * fields.Count);
        writer.Write(fields.Sum(f => f.Value.Length));
        foreach (var f in fields) { writer.Write(f.Key); writer.Write(f.Value.Length); }
        foreach (var f in fields) writer.Write(f.Value);
        Save("Messages/42.olk15Message", null, buffer.ToArray());
        return Assert.Single(ProfileCatalog.Read(Catalog, 1));
    }

    private const string Ics = "BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\nUID:1@test\r\nSUMMARY:Встреча\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    private ProfileRecord WithCatalogMetadata() =>
        Assert.Single(ProfileCatalog.ReadForCache(Catalog, 1, new HashSet<string> { "Messages/42.olk15Message" }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CatalogEnvelopeIsOptInAndPreservesCalendar(bool calendar)
    {
        var original = CacheOnly(catalogOnly: true, calendar: calendar ? Ics : null);
        Assert.True(ProfileRecovery.ReadCachedHtml(root.FullName, original).Mime.IsEmpty);
        var record = WithCatalogMetadata();
        var result = ProfileRecovery.ReadCachedHtml(root.FullName, record);
        Assert.Equal(RecoveryIssue.None, result.Issue);
        Assert.Equal(result.OutputSha256, ProfileRecovery.ReadCachedHtml(root.FullName, record).OutputSha256);
        using var mail = MimeKit.MimeMessage.Load(new MemoryStream(result.Mime.ToArray()));
        Assert.Equal("catalog", mail.Headers["X-Olk15-Envelope"]);
        Assert.Equal("11", mail.Headers["X-Olk15-Folder-Id"]);
        Assert.Equal(2, mail.To.Count);
        Assert.Single(mail.Cc);
        Assert.Equal("id@test", mail.MessageId);
        Assert.Equal(1546300800, mail.Date.ToUnixTimeSeconds());
        if (!calendar) { Assert.Empty(mail.Attachments); return; }
        var part = Assert.IsType<MimeKit.MimePart>(Assert.Single(mail.Attachments));
        Assert.Equal("event.ics", part.FileName);
        using var content = new MemoryStream();
        part.Content!.DecodeTo(content);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(Ics), content.ToArray());
        Save("Message Sources/42.olk15MsgSource", "crSM", "exists"u8.ToArray());
        Assert.Equal(RecoveryIssue.Ambiguous, ProfileRecovery.ReadCachedHtml(root.FullName, record).Issue);
    }

    [Theory]
    [InlineData("ATTACH:cid:file", RecoveryIssue.MissingPart)]
    [InlineData("ATTA\r\n CH;FMTTYPE=text/plain:cid:file", RecoveryIssue.MissingPart)]
    [InlineData("BEGIN:VEVENT", RecoveryIssue.InvalidData)]
    [InlineData("UID:duplicate@test", RecoveryIssue.InvalidData)]
    [InlineData("BEGIN:VALARM", RecoveryIssue.InvalidData)]
    public void CalendarRejectsUnresolvedPayloads(string line, RecoveryIssue issue)
    {
        CacheOnly(catalogOnly: true, calendar: Ics.Replace("END:VEVENT", line + "\r\nEND:VEVENT"));
        Assert.Equal(issue, ProfileRecovery.ReadCachedHtml(root.FullName, WithCatalogMetadata()).Issue);
    }

    [Theory]
    [InlineData("UID:1@test", "")]
    [InlineData("UID:1@test", "UID: ")]
    [InlineData("BEGIN:VEVENT\r\nUID:1@test", "UID:1@test\r\nBEGIN:VEVENT")]
    public void CalendarRequiresEventUid(string original, string replacement)
    {
        CacheOnly(catalogOnly: true, calendar: Ics.Replace(original, replacement));
        Assert.Equal(RecoveryIssue.InvalidData, ProfileRecovery.ReadCachedHtml(root.FullName, WithCatalogMetadata()).Issue);
    }

    [Theory]
    [InlineData("Message_Hidden=1")]
    [InlineData("Message_IsOutgoingMessage=1")]
    [InlineData("Message_ToRecipientAddressList='one@test'||char(13)||'Bcc: other@test'")]
    public void CatalogEnvelopeRejectsUnsafeRows(string update)
    {
        CacheOnly(catalogOnly: true);
        using (var db = new SqliteConnection($"Data Source={Catalog};Pooling=False"))
        {
            db.Open();
            Execute(db, "UPDATE Mail SET " + update);
        }
        Assert.True(ProfileRecovery.ReadCachedHtml(root.FullName, WithCatalogMetadata()).Mime.IsEmpty);
    }

    [Theory]
    [InlineData("multipart/related")]
    [InlineData("application/ms-tnef")]
    [InlineData("application/vnd.ms-tnef")]
    public void ProjectsOnlyCachedHtmlForSupportedWrappers(string mime)
    {
        var result = ProfileRecovery.ReadCachedHtml(root.FullName, CacheOnly(mime: mime));
        Assert.Equal(RecoveryIssue.None, result.Issue);
        using var mail = MimeKit.MimeMessage.Load(new MemoryStream(result.Mime.ToArray()));
        Assert.Equal("text/html", mail.Body!.ContentType.MimeType);
        Assert.Equal("cached-html", mail.Headers["X-Olk15-Recovery"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CacheProjectionIsExplicitDeterministicAndLabelled(bool file)
    {
        var record = CacheOnly("Bcc: secret@test\r\n", file: file);
        var result = ProfileRecovery.ReadCachedHtml(root.FullName, record);
        Assert.Equal(RecoveryIssue.None, result.Issue);
        Assert.True(result.Reconstructed);
        Assert.Equal(result.OutputSha256, ProfileRecovery.ReadCachedHtml(root.FullName, record).OutputSha256);
        Assert.True(ProfileRecovery.ReadOffline(root.FullName, record).Mime.IsEmpty);
        using var mail = MimeKit.MimeMessage.Load(new MemoryStream(result.Mime.ToArray()));
        Assert.Equal("cached-html", mail.Headers["X-Olk15-Recovery"]);
        Assert.Equal("id@test", mail.MessageId);
        Assert.Equal("<html>Тест</html>", mail.HtmlBody);
        Assert.Empty(mail.Bcc);
        if (!file) { Assert.Empty(mail.Attachments); return; }
        using var decoded = new MemoryStream();
        Assert.IsType<MimeKit.MimePart>(Assert.Single(mail.Attachments)).Content!.DecodeTo(decoded);
        Assert.Equal("abc"u8.ToArray(), decoded.ToArray());
    }

    [Theory]
    [InlineData("DKIM-Signature: v=1\r\n", RecoveryIssue.ProtectedContent)]
    [InlineData("Message-ID: <another@test>\r\n", RecoveryIssue.Ambiguous)]
    [InlineData("\r\nInjected", RecoveryIssue.InvalidData)]
    [InlineData("Cc: a@test\r\nCc: b@test\r\n", RecoveryIssue.Ambiguous)]
    [InlineData("Reply-To: a@test\r\nReply-To: b@test\r\n", RecoveryIssue.Ambiguous)]
    public void CacheRejectsUntrustedHeaders(string extra, RecoveryIssue issue)
    {
        var result = ProfileRecovery.ReadCachedHtml(root.FullName, CacheOnly(extra));
        Assert.Equal(issue, result.Issue);
        Assert.True(result.Mime.IsEmpty);
    }

    [Theory]
    [InlineData("<!-- <img src='cid:missing'> -->", RecoveryIssue.None)]
    [InlineData("cid:missing", RecoveryIssue.None)]
    [InlineData("<img src='cid&#58;missing'>", RecoveryIssue.MissingPart)]
    [InlineData("<a href='cid:missing'>PDF</a>", RecoveryIssue.MissingPart)]
    [InlineData("<p style='background:url(cid:missing)'>x</p>", RecoveryIssue.MissingPart)]
    [InlineData("<img srcset='cid:missing 1x'>", RecoveryIssue.MissingPart)]
    public void CacheChecksResourceContexts(string markup, RecoveryIssue expected)
    {
        var record = CacheOnly(html: $"<html>{markup}</html>");
        Assert.Equal(expected, ProfileRecovery.ReadCachedHtml(root.FullName, record).Issue);
    }

    private static void AssertUnsupported(RecoveryResult result, string reason)
    {
        Assert.Equal(RecoveryIssue.UnsupportedStructure, result.Issue);
        Assert.Equal(reason, result.StructureReason);
        Assert.Null(result.FailureDetail);
        Assert.Null(result.OutputSha256);
        Assert.True(result.Mime.IsEmpty);
    }

    [Theory]
    [InlineData("<img src='cid:'><img src='cid:%01'>", "EmptyCid")]
    [InlineData("<img src='cid:%01'>", "CidControl")]
    public void CacheKeepsFirstHtmlRejection(string html, string reason)
    {
        var record = CacheOnly(html: $"<html>{html}</html>");
        AssertUnsupported(ProfileRecovery.ReadCachedHtml(root.FullName, record), "Cache/Html/" + reason);
    }

    [Theory]
    [InlineData("HtmlLengthLimit")]
    [InlineData("HtmlMarkupLimit")]
    [InlineData("CidLengthLimit")]
    [InlineData("CidCountLimit")]
    public void CacheResourceLimits(string reason)
    {
        string markup = reason switch
        {
            "HtmlLengthLimit" => new string('a', 4 * 1024 * 1024),
            "HtmlMarkupLimit" => new string('<', 100001),
            "CidLengthLimit" => $"<img src='cid:{new string('a', 1025)}'>",
            _ => string.Concat(Enumerable.Range(0, 4097).Select(i => $"<img src='cid:{i}'>"))
        };
        var record = CacheOnly(html: $"<html>{markup}</html>");
        AssertUnsupported(ProfileRecovery.ReadCachedHtml(root.FullName, record), "Cache/Html/" + reason);
    }

    [Theory]
    [InlineData("attachment; filename=test.bin", "inline", "MissingDisposition")]
    [InlineData("filename=test.bin; ", "", "MissingFilename")]
    [InlineData("size=3", "size=3\r\nContent-ID: <image@test>", "AttachmentCid")]
    [InlineData("base64", "quoted-printable", "Encoding/QuotedPrintable")]
    [InlineData("base64", "8bit", "Encoding/Other")]
    public void DetachedStructureReasons(string from, string to, string reason)
    {
        using (var db = Create()) { }
        Files(attachment: Attachment.Replace(from, to));
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        AssertUnsupported(ProfileRecovery.ReadOffline(root.FullName, record, true), "Detached/" + reason);
    }

    [Theory]
    [InlineData("Content-Type: message/rfc822\r\n\r\nSubject: nested\r\n\r\nHello", "BodyNestedMessage")]
    [InlineData("Content-Type: text/calendar\r\n\r\nHello", "BodyMediaType")]
    [InlineData("Content-Type: text/plain\r\nContent-Disposition: attachment\r\n\r\nHello", "BodyIsAttachment")]
    [InlineData("Content-Type: text/plain\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\nHello", "BodyEncoding/QuotedPrintable")]
    [InlineData("Content-Type: multipart/alternative; boundary=z\r\n\r\n--z\r\n" + Body + "\r\n--z--\r\n", "BodyMultipart")]
    public void StrictBodyStructureReasons(string body, string reason)
    {
        using (var db = Create()) { }
        Files(body);
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        AssertUnsupported(ProfileRecovery.ReadOffline(root.FullName, record, true), "Strict/" + reason);
    }

    [Fact]
    public void UnnamedRelatedImageSurvivesRoundTrip()
    {
        var record = CacheOnly(html: "<html><img src='cid:picture%40test'></html>", file: true);
        Save("Message Attachments/42.olk15MsgAttachment", "cttA",
            "Content-Type: image/png\r\nContent-ID: <picture@test>\r\nContent-Transfer-Encoding: base64\r\n\r\nYWJj"u8.ToArray());
        var result = ProfileRecovery.ReadCachedHtml(root.FullName, record);
        Assert.Equal(RecoveryIssue.None, result.Issue);
        using var mail = MimeKit.MimeMessage.Load(new MemoryStream(result.Mime.ToArray()));
        var related = Assert.IsType<MimeKit.MultipartRelated>(mail.Body);
        Assert.Equal("picture@test", related[1].ContentId);
    }

    [Fact]
    public void CacheRejectsMissingContent()
    {
        var record = CacheOnly(html: "<html><img src='cid:missing'></html>");
        Assert.Equal(RecoveryIssue.MissingPart, ProfileRecovery.ReadCachedHtml(root.FullName, record).Issue);
    }

    [Theory]
    [InlineData("photo.png", "")]
    [InlineData("photo.png@test", "")]
    [InlineData("picture@test", "Content-Location: cid:picture@test\r\n")]
    [InlineData("picture@test", "X-Attachment-Id: picture@test\r\n")]
    [InlineData("picture%2540test", "Content-ID: <picture@test>\r\n")]
    [InlineData("picture%40test", "Content-ID: <picture@test>\r\n", RecoveryIssue.None)]
    public void CacheRequiresContentIdEvenForOneLinkedImage(string reference, string headers,
        RecoveryIssue expected = RecoveryIssue.MissingPart)
    {
        var record = CacheOnly(html: $"<html><img src='cid&#58;{reference}'></html>", file: true);
        Save("Message Attachments/42.olk15MsgAttachment", "cttA", System.Text.Encoding.ASCII.GetBytes(
            "Content-Type: image/png\r\n" + headers +
            "Content-Disposition: attachment; filename=photo.png; size=3\r\nContent-Transfer-Encoding: base64\r\n\r\nYWJj"));
        var result = ProfileRecovery.ReadCachedHtml(root.FullName, record);
        Assert.Equal(expected, result.Issue);
        if (expected == RecoveryIssue.None)
        {
            Assert.False(result.Mime.IsEmpty);
            return;
        }
        Assert.Equal("InlineReference", result.FailureDetail);
        Assert.True(result.Mime.IsEmpty);
        Assert.Null(result.OutputSha256);
    }

    [Fact]
    public void ReferencedAttachmentWithoutRelatedGroupStaysMixed()
    {
        var record = CacheOnly(html: "<html><img src='cid:two@test'></html>", file: true);
        Save("Message Attachments/42.olk15MsgAttachment", "cttA",
            "Content-Type: image/png\r\nContent-ID: <two@test>\r\nContent-Disposition: attachment; filename=two.png\r\nContent-Transfer-Encoding: base64\r\n\r\nYWJj"u8.ToArray());
        var result = ProfileRecovery.ReadCachedHtml(root.FullName, record);
        Assert.Equal(RecoveryIssue.None, result.Issue);
        using var mail = MimeKit.MimeMessage.Load(new MemoryStream(result.Mime.ToArray()));
        var mixed = Assert.IsType<MimeKit.Multipart>(mail.Body);
        Assert.True(mixed.ContentType.IsMimeType("multipart", "mixed"));
        Assert.True(mixed[1].IsAttachment);
    }

    [Theory]
    [InlineData("two@test", "image/png", false, RecoveryIssue.None)]
    [InlineData("two@test", "image/png", true, RecoveryIssue.None)]
    [InlineData("TWO@test", "image/png", false, RecoveryIssue.MissingPart)]
    [InlineData("one@test", "image/png", false, RecoveryIssue.Ambiguous)]
    [InlineData("two@test", "application/pdf", false, RecoveryIssue.MissingPart)]
    [InlineData("two%40test", "image/png", false, RecoveryIssue.MissingPart)]
    public void RelatedCacheRequiresExactImageBinding(string id, string type, bool reverse, RecoveryIssue expected)
    {
        var record = CacheOnly(html: "<html><img src='cid:one@test'><img src='cid:two%40test'></html>",
            file: true, secondFile: true);
        const string second = "Message Attachments/43.olk15MsgAttachment";
        Save("Message Attachments/42.olk15MsgAttachment", "cttA",
            "Content-Type: image/png\r\nContent-ID: <one@test>\r\nContent-Transfer-Encoding: base64\r\n\r\nYWJj"u8.ToArray());
        Save(second, "cttA", System.Text.Encoding.ASCII.GetBytes(
            $"Content-Type: {type}\r\nContent-ID: <{id}>\r\nContent-Disposition: attachment; filename=two.png; size=3\r\n" +
            "Content-Transfer-Encoding: base64\r\n\r\nZGVm"), blockSuffix: 4);
        if (reverse) record.Files.Reverse();
        var result = ProfileRecovery.ReadCachedHtml(root.FullName, record);
        Assert.Equal(expected, result.Issue);
        if (expected != RecoveryIssue.None)
        {
            Assert.True(result.Mime.IsEmpty);
            Assert.Null(result.OutputSha256);
            return;
        }
        using var mail = MimeKit.MimeMessage.Load(new MemoryStream(result.Mime.ToArray()));
        var related = Assert.IsType<MimeKit.MultipartRelated>(mail.Body);
        var part = Assert.Single(related.OfType<MimeKit.MimePart>(), p => p.ContentId == "two@test");
        Assert.True(part.IsAttachment);
        Assert.Equal("two.png", part.FileName);
        using var content = new StreamReader(part.Content!.Open());
        Assert.Equal("def", content.ReadToEnd());
        Assert.Equal(result.OutputSha256, ProfileRecovery.ReadCachedHtml(root.FullName, record).OutputSha256);
    }

    [Theory]
    [InlineData("Message_PartiallyDownloaded=1", RecoveryIssue.UnknownExpectation)]
    [InlineData("Message_TimeSent=0", RecoveryIssue.IdentityMismatch)]
    [InlineData("Message_MessageID='different@test'", RecoveryIssue.IdentityMismatch)]
    [InlineData("Message_HasAttachment=1", RecoveryIssue.MissingPart)]
    public void CacheRequiresCatalogEvidence(string update, RecoveryIssue expected)
    {
        CacheOnly();
        using (var db = new SqliteConnection($"Data Source={Catalog};Pooling=False"))
        {
            db.Open();
            Execute(db, "UPDATE Mail SET " + update);
        }
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        var result = ProfileRecovery.ReadCachedHtml(root.FullName, record);
        Assert.Equal(expected, result.Issue);
        Assert.True(result.Mime.IsEmpty);
    }

    [Fact]
    public void RelocatedAttachmentRequiresUniqueBlockAndRevalidatesOnRead()
    {
        var record = CacheOnly(file: true);
        string folder = Path.Combine(root.FullName, "Message Attachments");
        string moved = Path.Combine(folder, "renamed.olk15MsgAttachment");
        File.Move(Path.Combine(folder, "42.olk15MsgAttachment"), moved);
        var index = AttachmentIndex.ReadOffline(root.FullName);
        Assert.Equal(1, index.UniqueBlocks);
        Assert.Equal(RecoveryIssue.None, ProfileRecovery.ReadCachedHtmlWithIndex(root.FullName, record, index).Issue);
        File.Copy(moved, Path.Combine(folder, "other.olk15MsgAttachment"));
        var duplicate = AttachmentIndex.ReadOffline(root.FullName);
        Assert.Equal(1, duplicate.AmbiguousBlocks);
        Assert.Equal(RecoveryIssue.MissingFile, ProfileRecovery.ReadCachedHtmlWithIndex(root.FullName, record, duplicate).Issue);
        using (var stream = File.OpenWrite(moved)) { stream.Position = 16; stream.WriteByte(9); }
        Assert.Equal(RecoveryIssue.IdentityMismatch, ProfileRecovery.ReadCachedHtmlWithIndex(root.FullName, record, index).Issue);
    }

    [Fact]
    public void CacheRejectsMissingLinkedFile()
    {
        var record = CacheOnly(file: true);
        File.Delete(Path.Combine(root.FullName, "Message Attachments/42.olk15MsgAttachment"));
        Assert.Equal(RecoveryIssue.MissingFile, ProfileRecovery.ReadCachedHtml(root.FullName, record).Issue);
    }

    [Theory]
    [InlineData("01", Olk15Kind.MessageSource)]
    [InlineData("02", Olk15Kind.Attachment)]
    public void RejectsSubstitutedClassicBlocks(string key, Olk15Kind kind)
    {
        Files();
        using (var db = Create())
            foreach (var table in new[] { "Blocks", "Mail_OwnedBlocks" })
                Execute(db, $"UPDATE {table} SET BlockID=x'0300000000000000000000000000000000000001' WHERE BlockID=x'{key}'");
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        var evidence = ProfileRecovery.InspectFiles(root.FullName, record).Single(x => x.Kind == kind);
        Assert.Equal(RecoveryIssue.IdentityMismatch, evidence.Issue);
        Assert.Null(evidence.Sha256);
        Assert.Equal(RecoveryIssue.IdentityMismatch, ProfileRecovery.ReadOffline(root.FullName, record, true).Issue);
    }

    [Fact]
    public void ReadsMatchingClassicBlockIdFromHeader()
    {
        const string block = "03000000000102030405060708090A0B0C0D0E0F";
        Files();
        using (var db = Create())
            foreach (var table in new[] { "Blocks", "Mail_OwnedBlocks" })
                Execute(db, $"UPDATE {table} SET BlockID=x'{block}' WHERE BlockID=x'01'");
        var path = Path.Combine(root.FullName, "Message Sources/42.olk15MsgSource");
        using (var stream = File.OpenWrite(path))
        {
            stream.Position = 12;
            stream.Write(Convert.FromHexString(block));
        }
        using (var stream = File.OpenRead(path))
            Assert.Equal(block, Olk15Item.Read(stream).BlockId);
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        Assert.All(ProfileRecovery.InspectFiles(root.FullName, record),
            file => Assert.Equal(RecoveryIssue.None, file.Issue));
        Assert.Equal(RecoveryIssue.None, ProfileRecovery.ReadOffline(root.FullName, record, true).Issue);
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
            [1, 0, 0, 0, 20, 0, 0, 0, 4, 0, 0, 0, 33, 0, 0, 13, 4, 0, 0, 0, 0, 0, 0, 0]);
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
    [InlineData("UPDATE Blocks SET PathToDataFile='Message%20Attachments/%2e%2e/a.olk15MsgAttachment' WHERE BlockID=x'02'", RecoveryIssue.UnsafePath)]
    [InlineData("DELETE FROM Mail_OwnedBlocks WHERE BlockID=x'02'", RecoveryIssue.MissingPart)]
    [InlineData("DELETE FROM Mail_OwnedBlocks WHERE BlockID=x'01'", RecoveryIssue.NoSource)]
    [InlineData("UPDATE Mail SET Message_MessageID='wrong@test'", RecoveryIssue.IdentityMismatch)]
    [InlineData("UPDATE Mail SET PathToDataFile='Messages/missing.olk15Message'", RecoveryIssue.MissingFile)]
    public void WithholdsUnsafeOutput(string sql, RecoveryIssue expected)
    {
        using (var db = Create()) Execute(db, sql);
        Files();
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        var result = ProfileRecovery.ReadOffline(root.FullName, record, true);
        Assert.Equal(expected, result.Issue);
        Assert.True(result.Mime.IsEmpty);
    }

    [Theory]
    [InlineData("YWJjZGVm", "size=512", "DeclaredLarger", "NeedsIndependentEvidence")]
    [InlineData("YWJj", "size=6", "DeclaredLarger", "NeedsIndependentEvidence")]
    [InlineData("YWJj", "size=2", "DeclaredSmaller", "OutsideScope")]
    [InlineData("YWJj", "size=6; size=6", "DeclaredLarger", "OutsideScope")]
    public void NativeSizeAuditCannotCertifyCompleteness(string encoded, string size, string reason, string shadow)
    {
        // Removing the final quartet from "abcdef" leaves valid Base64 for "abc".
        var part = Attachment.Replace("size=3", size).Replace("YWJj", encoded);
        Files("Content-Type: multipart/mixed; boundary=z\r\n\r\n--z\r\n" + Body +
            "\r\n--z\r\n" + part + "\r\n--z--\r\n");
        var record = new ProfileRecord(42, 1, 11, "Messages/42.olk15Message", "id@test", true, [10, 11])
        {
            PartiallyDownloaded = false, NativeSources = 1
        };
        record.Files.Add((Olk15Kind.MessageSource, "Message Sources/42.olk15MsgSource",
            "0300000000000000000000000000000000000000"));
        var report = new RecoveryInventory();
        RecoveryResult Read(ResourceAudit? audit) => ProfileRecovery.Recover(root.FullName, record,
            true, null, default, File.OpenRead, live: true, audit: audit);
        var strict = Read(null);
        var audited = Read(new ResourceAudit(report));
        foreach (var result in new[] { strict, audited })
        {
            Assert.Equal(RecoveryIssue.MissingPart, result.Issue);
            Assert.Equal(reason, result.FailureDetail);
            Assert.True(result.Mime.IsEmpty);
            Assert.Null(result.OutputSha256);
        }
        Assert.Equal(1L, Assert.Single(report.NativeSizeShadow).Value);
        Assert.Equal(1L, report.NativeSizeShadow[shadow]);
        if (shadow == "NeedsIndependentEvidence")
            Assert.Equal(new KeyValuePair<string, long>("NoReferenceProvider", 1), Assert.Single(report.NativeSizeEvidence));
        else
            Assert.Empty(report.NativeSizeEvidence);
    }

    [Theory]
    [InlineData("size=4", "DeclaredLarger")]
    [InlineData("size=2", "DeclaredSmaller")]
    public void DiagnosesSizeWithoutAcceptingDetachedData(string size, string reason)
    {
        using (var db = Create()) { }
        Files(attachment: Attachment.Replace("size=3", size));
        var record = Assert.Single(ProfileCatalog.Read(Catalog, 1));
        var result = ProfileRecovery.ReadOffline(root.FullName, record, true);
        Assert.Equal(RecoveryIssue.InvalidData, result.Issue);
        Assert.Equal(reason, result.FailureDetail);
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
        Save("Messages/42.olk15Message", null, [0, 0, 0, 0, 12, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal(RecoveryIssue.UnknownExpectation, ProfileRecovery.ReadOffline(root.FullName, record, true).Issue);
    }

    public void Dispose() => root.Delete(true);
}
