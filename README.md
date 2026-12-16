# Olk15.Reader

Read classic Outlook for Mac snapshots with .NET 10. Outlook is not required.

## Install

For a published release, run `dotnet add package Olk15.Reader` in your app directory.

To use the local build, run these commands from the repository root.

```sh
dotnet pack src/Olk15.Reader -c Release -o artifacts
dotnet add path/to/App.csproj package Olk15.Reader --version 1.1.0 --no-restore
dotnet restore path/to/App.csproj --source ./artifacts --source https://api.nuget.org/v3/index.json
```

## Read a file

Pass a file path as the first argument to this console app.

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

| Input | Available data |
| --- | --- |
| `.olk15Message` | IDs, subject, preview, HTML, iCalendar bytes and attachment count |
| `.olk15MsgSource` | Original MIME payload and a MimeKit message |
| `.olk15MsgAttachment` | Original MIME payload and a detached MimeKit entity |
| `Outlook.sqlite` | Mail metadata for all accounts |

`Read` and `ReadAsync` start at the current position and leave the stream open. Use `ReadAsync(input, cancellationToken: token)` for cancellable reads. The default `maxBytes` is 32 MiB per file. MIME limits are 4,096 entities and 32 levels. Total memory use can exceed the input size.

A preview may be truncated. HTML and calendar data are optional. The reader does not join detached files or resolve folders. Sanitize HTML, choose safe attachment paths and keep original bytes for signature checks.

## Recover a message source

`OpenMessage()` checks outer multipart delimiters. Call `RestoreMessage()` on a damaged source to inspect the outcome.

```csharp
using var recovery = item.RestoreMessage();
Console.WriteLine(recovery.Status);
Console.WriteLine($"Parts to verify: {recovery.SuspectParts.Count}");
```

- **Unchanged** — The outer check passed or the body was not multipart.
- **MissingBoundary** — The message may be incomplete even if text is readable.
- **Realigned** — The reader found a closing delimiter after correcting a Base64 bit shift.

For a suspect part, call `recovery.Replace(part, verifiedBytes)`. It returns `Replaced`, `UnknownPart`, `ContentMismatch` or `InsufficientEvidence`. Use `TryReplace` for a boolean result. Verify copies independently. Surviving data alone cannot prove authenticity.

## Read a catalog

Close Outlook and use a trusted, checkpointed copy. Keep it unchanged during enumeration. SQLite immutable mode skips locking and change detection. Never delete WAL or rollback journals to bypass snapshot checks.

```csharp
using Olk15.Reader;

foreach (var row in Olk15Catalog.Read("Data/Outlook.sqlite"))
    Console.WriteLine(row.RelativePath is null ? "No path" : "Has path");
```

Validate paths and timestamp units. Structured logs can expose private fields.

## Test

```sh
dotnet run --file tools/reference.cs -- --check
dotnet test -c Release
```

Omit `-- --check` to regenerate the synthetic fixtures.

## Credits

MIT licensed. Format research drew on Thomas Maerz’s [olk15-export](https://github.com/thomasmaerz/olk15-export). Development included AI assistance. Dependencies retain their own licenses.
