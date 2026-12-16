# Olk15.Reader

.NET 10 library for reading classic Outlook for Mac snapshots without Outlook.

| Input | Data |
| --- | --- |
| `.olk15Message` | IDs, subject, preview, HTML, iCalendar bytes, attachment count |
| `.olk15MsgSource` | Raw MIME and a MimeKit message |
| `.olk15MsgAttachment` | Raw MIME and a detached MimeKit entity |
| `Outlook.sqlite` | Mail metadata across accounts |

## Install

Build locally from the repository root.

```sh
dotnet pack src/Olk15.Reader -c Release -o artifacts
dotnet add path/to/App.csproj package Olk15.Reader --version 1.1.0 --no-restore
dotnet restore path/to/App.csproj --source ./artifacts --source https://api.nuget.org/v3/index.json
```

## Read a file

```csharp
using Olk15.Reader;

using var input = File.OpenRead(args[0]);
var item = await Olk15Item.ReadAsync(input);

switch (item.Kind)
{
    case Olk15Kind.Message:
        Console.WriteLine($"Cached HTML: {item.Html != null}");
        break;
    case Olk15Kind.MessageSource:
        using (var mail = item.OpenMessage())
            Console.WriteLine($"Plain text: {mail.TextBody != null}");
        break;
    case Olk15Kind.Attachment:
        using (var part = item.OpenAttachment())
            Console.WriteLine(part.ContentType.MimeType);
        break;
}
```

`Read` and `ReadAsync` leave the stream open. The default 32 MiB limit covers input bytes only. MIME parsing allows 4,096 entities and 32 nesting levels.

Previews may be truncated. HTML and calendars are optional. Resolve folders and detached files separately. Sanitize HTML and validate attachment paths.

## Recover a message

`OpenMessage()` checks outer multipart boundaries. For damaged sources, inspect the recovery result.

```csharp
using var recovery = item.RestoreMessage();
Console.WriteLine(recovery.Status);
Console.WriteLine($"Parts to verify: {recovery.SuspectParts.Count}");
```

- **Unchanged** — No framing repair needed.
- **MissingBoundary** — The message may be incomplete.
- **Realigned** — A Base64 shift was corrected. Check suspect parts.

Use `recovery.Replace(part, verifiedBytes)` with independently verified copies. Keep originals for signature checks.

## Read a catalog

Close Outlook first. Use a trusted, checkpointed copy and keep it unchanged. Never delete WAL or rollback journals to bypass checks.

```csharp
using Olk15.Reader;

foreach (var row in Olk15Catalog.Read("Data/Outlook.sqlite"))
    Console.WriteLine(row.RelativePath is null ? "No path" : "Has path");
```

Validate paths and timestamp units. Avoid logging private fields.

## Test

```sh
dotnet run --file tools/reference.cs -- --check
dotnet test -c Release
```

Omit `-- --check` to regenerate fixtures.

## Credits

[MIT license](https://github.com/LVM-Mobile/Olk15.Reader/blob/main/LICENSE). Format research drew on Thomas Maerz’s [olk15-export](https://github.com/thomasmaerz/olk15-export). Developed with AI assistance.
