using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Olk15.Reader.Tests;

public class ReaderTests
{
    [Theory]
    [InlineData("<html>Привет 📬</html>")]
    [InlineData("<HTML lang='en'>Hello</HTML>")]
    public void RecoversOneRegion(string html)
    {
        using var stream = new MemoryStream([1, 2, 3, .. Encoding.Unicode.GetBytes(html), 255]);
        Assert.Equal(html, Olk15Message.ReadHtml(stream));
        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData("Subject only")]
    [InlineData("<html>truncated")]
    [InlineData("<html>a</html><html>b</html>")]
    [InlineData("<htmlx>bad</html>")]
    [InlineData("<html>bad\0text</html>")]
    [InlineData("<html</html>")]
    public void RejectsUncertainContent(string value) =>
        Assert.Null(Olk15Message.ExtractHtml(Encoding.Unicode.GetBytes(value)));

    [Fact]
    public void RejectsInvalidSurrogate()
    {
        byte[] bytes = [.. Encoding.Unicode.GetBytes("<html>"), 0, 216, .. Encoding.Unicode.GetBytes("</html>")];
        Assert.Null(Olk15Message.ExtractHtml(bytes));
    }

    [Fact]
    public void LimitsInput()
    {
        using var source = new MemoryStream(new byte[11]);
        Assert.Throws<InvalidDataException>(() => Olk15Message.ReadHtml(source, 10));
    }

    [Fact]
    public void FormattingCatalogRowsRedactsAllFields()
    {
        var row = new MailRow("id", "subject", "sender", "to", "cc", 42, "file");
        Assert.Equal("MailRow [redacted]", $"{row}");
        Assert.Equal("subject", row.Subject);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void ReadsSnapshotWithoutFollowingPaths(string journalMode)
    {
        var dir = Directory.CreateTempSubdirectory();
        string file = Path.Combine(dir.FullName, "Outlook # %23 & copy.sqlite");
        try
        {
            Assert.Throws<FileNotFoundException>(() => Olk15Catalog.Read(file).ToList());
            Assert.False(File.Exists(file));
            using (var db = new SqliteConnection($"Data Source={file};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode=" + journalMode;
                Assert.Equal(journalMode, cmd.ExecuteScalar());
                cmd.CommandText = """
                    CREATE TABLE Mail(Message_MessageID, Message_NormalizedSubject,
                        Message_SenderAddressList, Message_ToRecipientAddressList,
                        Message_CCRecipientAddressList, Message_TimeReceived, PathToDataFile);
                    INSERT INTO Mail VALUES ('a', 'Test', NULL, NULL, NULL, 42, '../outside');
                    INSERT INTO Mail VALUES (NULL, NULL, NULL, NULL, NULL, NULL, NULL);
                    """;
                cmd.ExecuteNonQuery();
            }
            var before = File.ReadAllBytes(file);
            var rows = Olk15Catalog.Read(file).ToArray();
            Assert.Equal(2, rows.Length);
            Assert.Contains(new MailRow("a", "Test", null, null, null, 42, "../outside"), rows);
            Assert.Contains(new MailRow(null, null, null, null, null, null, null), rows);
            Assert.Equal(rows, Olk15Catalog.Read(file).ToArray());
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Single(dir.GetFiles());
            Assert.Throws<OperationCanceledException>(() => Olk15Catalog.Read(file, new(true)).ToList());
            foreach (string suffix in new[] { "-wal", "-journal" })
            {
                File.WriteAllText(file + suffix, "");
                Assert.Throws<InvalidDataException>(() => Olk15Catalog.Read(file).ToList());
                File.Delete(file + suffix);
            }
        }
        finally { dir.Delete(true); }
    }
}
