# Olk15.Reader

Independent MIT-licensed .NET 10 reader for classic Outlook for Mac snapshots. Reads individual OLK15 records and MIME blocks without Outlook. Tested on a partial classic profile and synthetic fixtures. Keep the original archive. An extracted record alone cannot prove message completeness.

## Read one file

```csharp
using Olk15.Reader;

using var input = File.OpenRead(path);
var item = Olk15Item.Read(input);
switch (item.Kind)
{
    case Olk15Kind.Message:
        string? html = item.Html;
        ReadOnlyMemory<byte> ics = item.Calendar;
        // Calendar and HTML may coexist. Neither is required.
        break;
    case Olk15Kind.MessageSource:
        using (var mail = item.OpenMessage())
        {
            string? plain = mail.TextBody;
            string? originalHtml = mail.HtmlBody;
        }
        break;
    case Olk15Kind.Attachment:
        using (var part = item.OpenAttachment())
        {
            // Inspect the MimeKit entity before decoding to a caller-controlled stream.
        }
        break;
}
```

Read starts at the current position, leaves the input open and buffers one file up to 32 MiB by default. Override maxBytes explicitly for larger files. This limit covers input bytes only. MIME parts share the in-memory parsing buffer. Both MIME entry points reject trees exceeding 4,096 entities or 32 levels with `InvalidDataException`, including in recovery mode. These limits reduce memory use but do not cap total allocations. For bulk imports, process one file at a time and set a worker memory budget. Dispose returned MimeKit objects. Never render unsanitized HTML or trust attachment filenames.

* **Message** reads a class 3 property directory, checks sizes, skips unknown fields and exposes RecordId, MessageId, Subject, Preview, Html, Calendar and AttachmentCount. An absent attachment list yields a null count. Preview can be truncated. Html requires a complete UTF-16LE HTML region in the body field. Calendar preserves original bytes and checks the outer envelope only. Do not assume UTF-8. A null body may require a separate source block.
* **MessageSource** and **Attachment** expose exact MimePayload bytes after the recognized 40-byte block wrapper. Parsing is optional. Classic Mac CR-only line endings are normalized in a separate parsing buffer. For classic Mac MIME, the reader uses MimeKit part offsets to recover binary bodies from the original bytes, including nested binary parts. Use MimePayload for archival or signature verification. OpenMessage requires an outer opening delimiter followed by a closing delimiter in the multipart body by default. OpenMessage(requireClosingBoundary: false) permits recovery of a possibly incomplete multipart. Nested MIME integrity and signatures require separate checks. OpenAttachment parses a single MIME entity. Neither method automatically joins detached files.
* Invalid wrappers, malformed field sizes and invalid supported text encodings can raise InvalidDataException. MIME parsing can also raise FormatException. The legacy Olk15Message.ReadHtml and ExtractHtml methods search byte markers without validating a directory. Prefer Olk15Item for structured input.

## Recover a damaged message source

Keep `OpenMessage()` as the default. For a known damaged source, `OpenMessage(false)` attempts structural recovery and returns just the message. Use `RestoreMessage()` to inspect the outcome before exporting or using attachments.

```csharp
using var recovery = item.RestoreMessage();
Console.WriteLine(recovery.Status);
Console.WriteLine(recovery.SuspectParts.Count);

// Example for one suspect part and an independently verified copy supplied by the caller.
if (recovery.Status == Olk15RecoveryStatus.Realigned &&
    recovery.SuspectParts.Count == 1 &&
    recovery.TryReplace(recovery.SuspectParts[0], verifiedBytes, trustedDisplayName))
{
    recovery.Message.WriteTo(outputStream);
}
```

- **Unchanged** means the normal outer boundary check passed or the body was not multipart.
- **MissingBoundary** means the reader could not confirm an outer closing delimiter. Text may still be readable. An empty suspect list here gives no assurance of completeness.
- **Realigned** means the reader found a consistent change of bit alignment in wrapped Base64 data in a classic Mac source, reparsed the message and found the outer closing delimiter. Inspect `SuspectParts` for affected parts, including parts inside embedded messages. The list is a snapshot. Recheck it after replacements.

`TryReplace` accepts decoded bytes, never a path. It compares surviving 76-column Base64 lines, tolerating limited damage near bit shifts and certain ambiguous characters. A mismatch returns false without replacing the part. A match cannot establish authenticity or recover missing bytes. Verify each candidate independently, for example with a known hash. Supply a trusted display name if the original filename encoding is damaged. The reader does not search for files, merge competing copies, or repair PDF or workbook internals.

Recovery can allocate additional parsing buffers. Keep the original `MimePayload` for archival use. Treat recovered messages as reconstructions and verify any signatures on the original data.

## Read a copied catalog

Use a trusted offline, checkpointed copy of Outlook.sqlite. Close Outlook before copying. The reader opens the snapshot with [SQLite immutable mode](https://sqlite.org/uri.html#uriimmutable) to avoid creating sidecar files. SQLite skips locking and change detection in this mode. Keep the snapshot unchanged throughout enumeration and never use a live profile. The reader rejects WAL and rollback journal sidecars. Never discard sidecars to make a snapshot pass. The reader cannot detect missing sidecars.

```csharp
using Olk15.Reader;

foreach (MailRow row in Olk15Catalog.Read("Data/Outlook.sqlite"))
{
    Console.WriteLine(row.RelativePath is null ? "No path" : "Has path");
}
```

Each enumeration validates and opens the snapshot and streams rows for all accounts. Requires the seven classic Mail columns listed in Olk15Catalog.cs. Verify timestamp units against the source profile. `MailRow.ToString()` redacts all fields. Structured logging and serialization can still expose addresses, subjects and paths. Log only selected non-sensitive values. Catalog paths are untrusted metadata. The library never follows them. The caller must map ownership, validate paths, resolve folders and choose how to handle incomplete records. There is no network access, archive database integration or profile-wide export in this library.

## Build and package

```sh
python3 tools/reference.py --check
dotnet test -c Release
dotnet pack src/Olk15.Reader -c Release -o artifacts
```

Python is only needed to regenerate or check fixtures. Before publishing, verify package ownership, review dependency advisories and compare with known EML exports. See PLAN.md for validation criteria.

## Acknowledgements

Thanks to Thomas Maerz for [olk15-export](https://github.com/thomasmaerz/olk15-export), a Python project consulted during research into the OLK15 format. OLK15 format was tested on sousands emails and code developed with LLM tools.

## Microsoft SDK review

The [Outlook API catalog](https://learn.microsoft.com/en-us/office/client-developer/outlook/selecting-an-api-or-technology-for-developing-solutions-for-outlook) and [Graph mail overview](https://learn.microsoft.com/en-us/graph/outlook-mail-concept-overview) do not document a local OLK15 decoder. Microsoft.Data.Sqlite.Core provides database access, SQLitePCLRaw.bundle_e_sqlite3 supplies the engine and MimeKit parses MIME. Dependencies retain their own licenses.
