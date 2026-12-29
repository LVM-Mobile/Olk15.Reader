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
dotnet pack src/Olk15.Profile -c Release -o artifacts
dotnet add path/to/App.csproj package Olk15.Reader --version 1.2.0-preview.6 --no-restore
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

Reference `src/Olk15.Profile` or install the matching local `Olk15.Profile` package
for profile APIs. Both packages use the same preview version. The single-file
reader can be used independently.

This repository owns OLK15 decoding, catalog interpretation, attachment lookup,
MIME reconstruction and inventory. Archive.IMAP.Server consumes the libraries
through its OLK15 adapter. The adapter owns UID assignment, retries and publication.
The libraries have no IMAP or mail-archiver dependency.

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
The `partFailures` counts in verify output break down the first failed part
check per message. For example, `DeclaredLarger` means the MIME size estimate
exceeded the decoded bytes. These counts overlap `results`. A mismatch alone
cannot establish truncation. The library exposes the label as
`RecoveryResult.FailureDetail` and keeps the existing `Issue` value.

The `unsupported` map groups final `UnsupportedStructure` results by the
first failed check. For example, `Detached/MissingFilename` identifies an
unnamed detached attachment. The label is available as
`RecoveryResult.StructureReason`. File-only observations stay in `files`.
These labels do not change the acceptance rules or exit status.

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
files are missing. For classic 20-byte catalog identifiers, InspectFiles and
ReadOffline check each source and attachment against the block header exposed
by `Olk15Item.BlockId`. Other identifier lengths retain the previous path
and ownership checks. ReadOffline requires a matching cache record, a linked MIME
source, Message-ID evidence and a known attachment count. It accepts simple
text or HTML and flat mixed messages with named Base64 attachments. Opt-in
reconstruction adds detached attachments to a single text or HTML body in
block order and verifies their decoded hashes after serialization. Unknown
placement, mixed embedded/detached sets, protected structures, cache-only mail
and unsupported layouts are withheld. A successful result describes local
evidence only. Limits are 32 MiB per file and 64 MiB combined input or output.

When live reconstruction converts CR-only native mail to CRLF, hard line
breaks in quoted-printable text can change the decoded bytes. If the usual
round trip fails only on inline text resources with Content-IDs, the reader
tries Base64 for those parts. It checks the original resource hashes, text,
message identity and inline references again before publication. This fallback
does not apply to signed mail, named files or attachments.

### Attachment evidence

`Olk15Item.AttachmentDescriptors` exposes the nested block ID, file type,
content type, Unicode filename and an unverified name or identifier. These
are cache hints. Only catalog ownership and validated block headers can
establish a file association. A null element preserves an unreadable entry.
Lists over 4096 entries expose only their count.

For native messages, `NativeSizeShadow/NeedsIndependentEvidence` counts
messages whose decoded attachments are shorter than declared and which
passed the other diagnostic checks. Removing a full Base64 quartet can leave
valid encoding and intact MIME boundaries. The reader withholds the message.
`NativeSizeEvidence/NoReferenceProvider` means no external comparison ran.

To investigate, use a trusted export obtained independently of the affected
Outlook profile. For every disputed part, establish a unique link to the same
account, immutable message version and attachment. Compare the decoded byte
length and SHA-256 with the complete original. A filename, Content-ID or
Message-ID alone cannot establish that link. The inventory has no export
importer and never publishes a message based on these diagnostics.

### Recover a cached HTML representation

For a trusted static tree, call `ProfileRecovery.ReadCachedHtml(root, record)`
separately. Check `Issue == RecoveryIssue.None` and `Reconstructed` before using
`Mime`. The catalog must identify the record, folder, sent time and download
state. The reader checks cached transport headers against the record, requires
an HTML body, and checks linked attachment blocks, Base64 and decoded hashes.
AngleSharp parses HTML locally without fetching resources. The profile checks
CID targets in common URL attributes, srcset and simple CSS url() references.
When HTML already has a multipart/related group, the reader includes named
image attachments there if a unique Content-ID matches an image reference
exactly. It preserves their attachment disposition, filename and decoded bytes.
It withholds unresolved targets, conflicting image types and partial downloads.
HTML exceeding 4 Mi characters or 100,000 opening angle brackets is withheld.
Content-Location links and complex CSS are outside this check. A successful
check cannot establish that Outlook downloaded every part. To include relocated
attachments, build `AttachmentIndex.ReadOffline(root)` and pass the result to
`ReadCachedHtmlWithIndex`. Only missing files with a unique matching block ID
in the same static tree are eligible. The reader rechecks the ID on each read.

Use `ProfileCatalog.ReadForCache` with an explicit set of relative cache paths
to allow envelope reconstruction for incoming, visible messages without
transport headers. The catalog supplies sender, recipients and sent time.
These messages carry `X-Olk15-Envelope: catalog` and the numeric original
folder ID. A cached event can be included as a passive `event.ics` attachment
when the native source is absent. Calendar attachment references and ambiguous
event structures are withheld. A present native source takes precedence.

The generated message carries `X-Olk15-Recovery: cached-html` and retains
the original Message-ID. It contains selected headers and the cached HTML.
It cannot reproduce the original MIME layout, plain-text alternatives, TNEF
properties or delivery history. TNEF support uses the cached HTML and linked
files only. It does not decode winmail.dat. A later original may be deduplicated against
this representation. Keep recovered mail identifiable in the destination.

### Experimental macOS catalog capture

```sh
dotnet run --file tools/profile.cs -- live-probe /path/to/Data/Outlook.sqlite
```

This explicit command invokes macOS sandbox-exec and sqlite3 in read-only mode
with writes restricted to private staging. It performs an online backup, checks
the private copy and discards it after reporting. Failure to start the sandbox
stops capture. Allow space for a full catalog copy. A process crash can leave
private temporary data. Keep the offline APIs on static copies. The experimental macOS `LiveProfile`
uses a captured catalog, guarded file access and file stamps. Use an absolute
catalog path and an account-specific attachment index outside the profile.
Dispose the profile when finished. `ReadCatalogAsync` returns discovery evidence.
`Eligible` filters candidates. On first read pass the candidate file stamps to
`Read` and check its result and file stamps before consuming bytes. Revalidate
an existing binding against the saved digest and length on every subsequent read.
For an unbound message restored from a saved catalog, `ReadPending` also
handles a device number change after a volume remount. It requires a matching
catalog fingerprint and a complete set of files moving together to the
captured catalog device. Paths, inodes, lengths and both timestamps must match.
Before binding, recheck the current candidates against
`attempt.RemountedCandidates ?? savedFiles` and verify the actual read stamps
and MIME digest. Only persist new evidence on a successful bind. The device
number alone cannot identify a volume or prove previous message contents.
The catalog fingerprint and content revision cover different evidence.
A live scan cannot guarantee an atomic snapshot of all external files.

`FixtureProfile` and `FixtureInventory` support generated or partial offline
macOS test datasets. Their looser discovery rules are separate from live eligibility.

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
