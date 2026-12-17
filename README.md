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

## Profile inventory and recovery (experimental)

The source checkout includes a separate `src/Olk15.Profile` project. Reference that
project to use the profile APIs. The published Reader 1.1.0 package contains the
single-file and offline catalog APIs only.

Use an explicit catalog path in a trusted, unchanging copy of the classic Data
directory. Substitute an account ID from the probe for 1.

```sh
dotnet run --file tools/profile.cs -- probe /copy/Data/Outlook.sqlite
dotnet run --file tools/profile.cs -- inventory /copy/Data/Outlook.sqlite 1
dotnet run --file tools/profile.cs -- verify /copy/Data/Outlook.sqlite 1
```

The probe lists numeric account IDs and aggregate counts. Inventory resolves
folder ID chains and counts owned blocks. Verify also checks individual files
and attempts reconstruction in memory. It prints aggregate JSON and writes no
messages. Exit 2 indicates partial results, 1 indicates an error and 130 means
cancelled. A completed scan can have zero deliverable messages. File counts,
message results and server mailbox coverage are separate concepts.

```csharp
using Olk15.Profile;

foreach (var record in ProfileCatalog.Read(catalogPath, accountId))
{
    var result = ProfileRecovery.ReadOffline(dataRoot, record, allowReconstruction: true);
    if (result.Issue != RecoveryIssue.None) continue;
    Console.WriteLine(result.Reconstructed ? "Rebuilt" : "Stored MIME");
    // Consume result.Mime before advancing. Keep revision and digest data private.
}
```

Use the same static tree for the catalog and files. Only trusted ordinary files
are supported. The offline path checks cannot protect against concurrent
replacement. InspectFiles can parse linked files independently even if other
files are missing. ReadOffline requires a matching cache record, a linked MIME
source, Message-ID evidence and a known attachment count. It accepts simple
text or HTML and flat mixed messages with named Base64 attachments. Opt-in
reconstruction adds detached attachments to a single text or HTML body in
block order and verifies their decoded hashes after serialization. Unknown
placement, mixed embedded/detached sets, protected structures, cache-only mail
and unsupported layouts are withheld. A successful result describes local
evidence only. Limits are 32 MiB per file and 64 MiB combined input or output.

### Experimental macOS catalog capture

```sh
dotnet run --file tools/profile.cs -- live-probe /path/to/Data/Outlook.sqlite
```

This explicit command invokes macOS sandbox-exec and sqlite3 in read-only mode
with writes restricted to private staging. It performs an online backup, checks
the private copy and discards it after reporting. Failure to start the sandbox
stops capture. Allow space for a full catalog copy. A process crash can leave
private temporary data. Only catalog capture has been exercised with a running
SQLite writer. Keep external file reads offline. See the [recovery plan](docs/ProfileRecoveryPlan.md)
for the remaining validation gates.

## Test

```sh
dotnet run --file tools/reference.cs -- --check
dotnet test -c Release
# macOS only, include the protected concurrent-writer test
OLK15_TEST_MAC_CAPTURE=1 dotnet test -c Release
```

Omit `-- --check` to regenerate fixtures.

## Credits

[MIT license](https://github.com/LVM-Mobile/Olk15.Reader/blob/main/LICENSE). Format research drew on Thomas Maerz’s [olk15-export](https://github.com/thomasmaerz/olk15-export). Developed with AI assistance.
