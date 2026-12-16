#:property TargetFramework=net10.0
#:property PublishAot=false
#:project ../src/Olk15.Reader/Olk15.Reader.csproj

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MimeKit;

if (args is not ([] or ["--check"]))
{
    Console.Error.WriteLine("Usage: dotnet run --file tools/reference.cs [-- --check]");
    return 2;
}

var builder = new BodyBuilder { TextBody = "Test", HtmlBody = "<html><body>Тест 🌍</body></html>" };
builder.Attachments.Add("test.bin", "abc"u8.ToArray());
using var message = new MimeMessage
{
    MessageId = "synthetic@example.invalid",
    From = { new MailboxAddress("", "sender@example.invalid") },
    To = { new MailboxAddress("", "recipient@example.invalid") },
    Subject = "Тест",
    Body = builder.ToMessageBody()
};

using var stream = new MemoryStream();
message.WriteTo(stream);
stream.Position = 0;
using var parsed = MimeMessage.Load(stream);
using var attachment = new MemoryStream();
((MimePart)parsed.Attachments.Single()).Content!.DecodeTo(attachment);
if (!attachment.ToArray().AsSpan().SequenceEqual("abc"u8))
    throw new InvalidDataException("Attachment round trip failed.");

string html = parsed.HtmlBody?.Trim() ?? throw new InvalidDataException("Missing HTML body.");
string subject = parsed.Subject ?? throw new InvalidDataException("Missing subject.");
byte[] body = Encoding.Unicode.GetBytes(html);
Fixture[] cases =
[
    new("mime-html", [0, 255, 1, .. body, 255], html),
    new("subject-only", Encoding.Unicode.GetBytes(subject), null),
    new("truncated", body[..^1], null),
    new("ambiguous", [.. body, .. body], null),
    new("wrong-endian", Encoding.BigEndianUnicode.GetBytes(html), null)
];

string json = JsonSerializer.Serialize(cases, new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    WriteIndented = true,
    NewLine = "\n"
});
foreach (var rune in html.EnumerateRunes())
{
    if (rune.IsBmp) continue;
    string symbol = rune.ToString();
    json = json.Replace(JsonEncodedText.Encode(symbol).ToString(), symbol);
}
byte[] content = Encoding.UTF8.GetBytes(json + "\n");
string tools = (string)AppContext.GetData("EntryPointFileDirectoryPath")!;
string path = Path.Combine(tools, "../tests/Olk15.Reader.Tests/reference.json");
if (args.Length == 0)
    File.WriteAllBytes(path, content);
else if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
{
    Console.Error.WriteLine("Synthetic fixtures differ.");
    return 1;
}
return 0;

record Fixture(string Name, byte[] Data, string? Expected);
