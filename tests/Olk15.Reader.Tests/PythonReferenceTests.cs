using System.Text.Json;
using Xunit;

namespace Olk15.Reader.Tests;

public class PythonReferenceTests
{
    public static IEnumerable<object?[]> Cases()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "reference.json");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        foreach (var row in doc.RootElement.EnumerateArray())
            yield return [row.GetProperty("name").GetString(),
                row.GetProperty("data").GetString(), row.GetProperty("expected").GetString()];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void RecoversPythonFixture(string name, string data, string? expected)
    {
        Assert.NotEmpty(name);
        Assert.Equal(expected, Olk15Message.ExtractHtml(Convert.FromBase64String(data)));
    }
}
