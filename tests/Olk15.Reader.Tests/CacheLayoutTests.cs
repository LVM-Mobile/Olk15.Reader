using System.Text;
using Xunit;

namespace Olk15.Reader.Tests;

public class CacheLayoutTests
{
    [Theory]
    [InlineData(8191)]
    [InlineData(8192)]
    public void RecoversHtmlAcrossStreamReadBoundaries(int offset)
    {
        const string html = "<html><body>sample</body></html>";
        byte[] bytes = [.. new byte[offset], .. Encoding.Unicode.GetBytes(html), 0x03, 0x00];
        using var stream = new MemoryStream(bytes);
        Assert.Equal(html, Olk15Message.ReadHtml(stream));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CalendarWithoutHtmlIsNotAnHtmlBody(bool wide)
    {
        const string calendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nEND:VCALENDAR\r\n";
        var encoding = wide ? Encoding.Unicode : Encoding.ASCII;
        Assert.Null(Olk15Message.ExtractHtml(encoding.GetBytes(calendar)));
    }
}
