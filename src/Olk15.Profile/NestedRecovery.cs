using MimeKit;

namespace Olk15.Profile;

public static partial class ProfileRecovery
{
    // One explicitly attached message in the native source. No detached
    // reconstruction, inference by filename, or reserialization of the EML.
    private static void ValidateNestedTree(MimeMessage message, ReadOnlySpan<byte> wire, ProfileRecord record)
    {
        if (record.HasAttachments != true || message.Body is not Multipart mixed ||
            !mixed.ContentType.IsMimeType("multipart", "mixed") || mixed.Count < 2 ||
            mixed[0] is MessagePart || mixed[0].IsAttachment)
            throw Unsupported("Nested/Placement");
        if (wire.Contains((byte)0)) throw new Rejected(RecoveryIssue.InvalidData);
        // Only canonical CRLF or the reader's existing CR-only conversion.
        if (wire.Contains((byte)'\n'))
        {
            for (int i = 0; i < wire.Length; i++)
            {
                if (wire[i] == '\n' || wire[i] == '\r' && (++i == wire.Length || wire[i] != '\n'))
                    throw Unsupported("Nested/LineEndings");
            }
        }
        else if (wire.Length + wire.Count((byte)'\r') > AggregateLimit)
            throw new Rejected(RecoveryIssue.LimitExceeded);

        int attachments = 0;
        void Visit(MimeEntity entity, bool direct, HashSet<string> ids)
        {
            if (IsProtected(entity)) throw new Rejected(RecoveryIssue.ProtectedContent);
            CheckHeaders(entity.Headers);
            if (entity.ContentId is { } cid && !ids.Add(cid))
                throw new Rejected(RecoveryIssue.Ambiguous);
            if (entity is Multipart multi)
            {
                RequirePlainTransfer(multi);
                foreach (var child in multi) Visit(child, ReferenceEquals(multi, mixed), ids);
                return;
            }
            if (entity is MessagePart part)
            {
                if (!direct || ++attachments > 1 || !part.ContentType.IsMimeType("message", "rfc822") ||
                    !part.IsAttachment)
                    throw Unsupported("Nested/Placement");
                // A wrapper ID is metadata only. ValidateResources deliberately
                // excludes MessagePart, so an HTML reference to it still fails.
                if (part.Headers.Contains("Content-ID") && string.IsNullOrWhiteSpace(part.ContentId))
                    throw new Rejected(RecoveryIssue.Ambiguous);
                RequirePlainTransfer(part);
                if (!ResourceAudit.ClearDeclaration(part, null)) throw Unsupported("Nested/DeclaredSize");
                var inner = part.Message;
                if (inner?.Body == null || string.IsNullOrWhiteSpace(inner.MessageId) ||
                    inner.MessageId == message.MessageId || inner.Date == DateTimeOffset.MinValue ||
                    inner.Headers.Count(h => h.Id == HeaderId.MessageId) != 1)
                    throw new Rejected(RecoveryIssue.IdentityMismatch);
                if (inner.Headers.Contains("DKIM-Signature")) throw new Rejected(RecoveryIssue.ProtectedContent);
                CheckHeaders(inner.Headers);
                Visit(inner.Body, false, new(StringComparer.Ordinal));
                return;
            }
            if (entity is not MimePart leaf || leaf.Content == null) throw Unsupported("Nested/Leaf");
            if (!ResourceAudit.ClearDeclaration(leaf, leaf.ContentDisposition?.Size))
                throw Unsupported("Nested/DeclaredSize");
            if (leaf.ContentTransferEncoding == ContentEncoding.Base64) return;
            if (leaf is not TextPart || leaf.IsAttachment || leaf.FileName != null)
                throw Unsupported("Nested/Transfer");
            if (leaf.ContentTransferEncoding == ContentEncoding.QuotedPrintable)
                CheckQuotedPrintable(leaf.Content.Stream ?? throw new Rejected(RecoveryIssue.InvalidData));
            else RequirePlainTransfer(leaf);
        }

        CheckHeaders(message.Headers);
        Visit(mixed, false, new(StringComparer.Ordinal));
        if (attachments != 1) throw Unsupported("Nested/Placement");
        if (!ShadowFraming.Matches(mixed, wire, includeMessages: true))
            throw Unsupported("Nested/Framing");
    }

    private static void CheckHeaders(HeaderList headers)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            if ((header.Field.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) ||
                header.Id is HeaderId.Date or HeaderId.MessageId or HeaderId.Subject or HeaderId.From) &&
                !seen.Add(header.Field)) throw Unsupported("Nested/DuplicateHeader");
        }
    }

    private static void RequirePlainTransfer(MimeEntity part)
    {
        if (part.Headers["Content-Transfer-Encoding"]?.Trim().ToLowerInvariant() is not (null or "7bit" or "8bit"))
            throw Unsupported("Nested/Transfer");
    }

    private static void CheckQuotedPrintable(Stream stream)
    {
        stream.Position = 0;
        try
        {
            int value;
            while ((value = stream.ReadByte()) != -1)
            {
                if (value != '=') continue;
                int next = stream.ReadByte();
                if (next == '\n' || next == '\r' && stream.ReadByte() == '\n') continue;
                if (!Uri.IsHexDigit((char)next) || !Uri.IsHexDigit((char)stream.ReadByte()))
                    throw new Rejected(RecoveryIssue.InvalidData, "QuotedPrintable");
            }
        }
        finally { stream.Position = 0; }
    }
}
