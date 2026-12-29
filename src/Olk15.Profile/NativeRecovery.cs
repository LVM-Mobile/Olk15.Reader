using System.Security.Cryptography;
using MimeKit;
using Olk15.Reader;
using Olk15.Reader.Internal;

namespace Olk15.Profile;

public static partial class ProfileRecovery
{
    private static RecoveryResult RecoverNative(Olk15Item source, MimeMessage message,
        ProfileRecord record, RecoveryResult result, bool reconstruct, ResourceAudit? audit, bool nestedTrial)
    {
        if (message.Date == DateTimeOffset.MinValue || message.Headers.Count(h => h.Id == HeaderId.MessageId) != 1)
            throw new Rejected(RecoveryIssue.IdentityMismatch);
        NativeLeaf[] original;
        int resources;
        try
        {
            if (nestedTrial) ValidateNestedTree(message, source.MimePayload.Span, record);
            original = InspectNative(message.Body!, audit: audit, nestedTrial: nestedTrial).ToArray();
            ValidateResources(message.Body!);
            resources = original.Count(p => p.Resource);
            if (!original.Any(p => !p.Resource)) throw Unsupported("Native/NoBody");
            if ((record.HasAttachments == true && resources == 0) || result.ExpectedParts > resources)
                throw new Rejected(RecoveryIssue.MissingPart, "AttachmentCount");
            if (result.ExpectedParts is int count && count != resources)
                throw new Rejected(RecoveryIssue.Ambiguous);
        }
        catch (Exception ex) when (audit?.FirstMismatch != null && Classify(ex) is { } issue)
        {
            // Structure subreasons belong only to final UnsupportedStructure outcomes.
            audit.Finish(issue == RecoveryIssue.UnsupportedStructure ? nameof(RecoveryIssue.UnsupportedStructure)
                : (ex as Rejected)?.Detail ?? issue.ToString());
            throw new Rejected(RecoveryIssue.MissingPart, audit.FirstMismatch);
        }
        // Never allow an inventory-only observation to reach wire construction.
        if (audit?.FirstMismatch is { } mismatch)
        {
            audit.Finish(message.Body is not Multipart multi ? "NotMultipart" :
                ShadowFraming.Matches(multi, source.MimePayload.Span) ? null : "MultipartFraming");
            throw new Rejected(RecoveryIssue.MissingPart, mismatch);
        }

        ReadOnlyMemory<byte> wire = source.MimePayload;
        if (wire.Span.IndexOf("\r\r"u8) >= 0 && !wire.Span.Contains((byte)'\n'))
        {
            if (!reconstruct) throw new Rejected(RecoveryIssue.ReconstructionRequired);
            wire = NativeMime.Wire(source);
            result.Reconstructed = true;
        }
        if (nestedTrial || result.Reconstructed || wire.Span.IndexOf("\r\r"u8) >= 0)
        {
            using var check = MimePayloadParser.Parse(MimePayloadParser.CreateParser(wire, wire));
            if (nestedTrial) ValidateNestedTree(check, wire.Span, record);
            ValidateResources(check.Body!);
            if (!SameHeaders(message, check))
                throw new Rejected(RecoveryIssue.Changed);
            var converted = InspectNative(check.Body!, nestedTrial: nestedTrial).ToArray();
            if (!original.SequenceEqual(converted))
            {
                if (!result.Reconstructed || nestedTrial)
                    throw new Rejected(RecoveryIssue.Changed);
                wire = PreserveInlineText(message, original, converted);
            }
        }
        result.EmbeddedParts = resources;
        result.OutputSha256 = Convert.ToHexString(SHA256.HashData(wire.Span));
        result.Mime = wire;
        return result;
    }

    private readonly record struct NativeLeaf(bool Resource, string Type, string? Name, string? Id, string Hash);

    private static bool SameHeaders(MimeMessage original, MimeMessage check) =>
        check.MessageId == original.MessageId && check.Date == original.Date && check.Subject == original.Subject;

    // CR-only Outlook MIME is parsed with LF delimiters. Expanding those to CRLF
    // can change decoded quoted-printable inline text. Encode just the affected
    // resources from the original parser and prove the entire round trip again.
    private static byte[] PreserveInlineText(MimeMessage message, NativeLeaf[] original, NativeLeaf[] converted)
    {
        var parts = message.BodyParts.ToArray();
        if (parts.Length != original.Length || converted.Length != original.Length)
            throw new Rejected(RecoveryIssue.Changed);
        for (int i = 0; i < original.Length; i++)
        {
            if (original[i] == converted[i]) continue;
            if (!original[i].Resource || original[i] with { Hash = converted[i].Hash } != converted[i] ||
                parts[i] is not TextPart { ContentId: not null, IsAttachment: false, FileName: null,
                    ContentTransferEncoding: ContentEncoding.QuotedPrintable } text)
                throw new Rejected(RecoveryIssue.Changed);
            text.ContentTransferEncoding = ContentEncoding.Base64;
        }
        using var output = new LimitedOutput();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(format, output);
        var bytes = output.ToArray();
        using var check = MimePayloadParser.Parse(MimePayloadParser.CreateParser(bytes, bytes));
        ValidateResources(check.Body!);
        if (!SameHeaders(message, check) || !original.SequenceEqual(InspectNative(check.Body!)))
            throw new Rejected(RecoveryIssue.Changed);
        return bytes;
    }

    private static IEnumerable<NativeLeaf> InspectNative(MimeEntity entity, bool root = false,
        ResourceAudit? audit = null, bool nestedTrial = false)
    {
        if (IsProtected(entity)) throw new Rejected(RecoveryIssue.ProtectedContent);
        if (entity is Multipart multi)
        {
            if (multi.Count == 0) throw Unsupported("Native/EmptyMultipart");
            if (multi.ContentType.MediaSubtype.ToLowerInvariant() is not ("mixed" or "alternative" or "related"))
                throw Unsupported("Native/MultipartSubtype");
            bool related = multi.ContentType.IsMimeType("multipart", "related");
            string? start = multi.ContentType.Parameters["start"]?.Trim('<', '>');
            if (related && start != null && multi.Count(child => child.ContentId == start) != 1)
                throw new Rejected(RecoveryIssue.Ambiguous);
            foreach (var child in multi)
            {
                bool isRoot = related && (start == null ? child == multi[0] : child.ContentId == start);
                foreach (var leaf in InspectNative(child, isRoot, audit, nestedTrial)) yield return leaf;
            }
            yield break;
        }
        if (nestedTrial && entity is MessagePart attached)
        {
            // ValidateNestedTree has proved this is a direct child of the outer
            // mixed container. Its own resources count only inside that message.
            var inner = attached.Message!;
            ValidateResources(inner.Body!);
            var leaves = InspectNative(inner.Body!).ToArray();
            if (!leaves.Any(p => !p.Resource)) throw Unsupported("Nested/NoBody");
            var signature = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new { inner.MessageId, inner.Date, inner.Subject, Leaves = leaves });
            yield return new NativeLeaf(true, "message/rfc822", attached.ContentDisposition?.FileName,
                attached.ContentId, Convert.ToHexString(SHA256.HashData(signature)));
            yield break;
        }
        if (entity is not MimePart part) throw Unsupported("Native/" + EntityKind(entity));
        if (part.Content == null) throw Unsupported("Native/MissingContent");
        int? validated = part.ContentTransferEncoding == ContentEncoding.Base64 ? ValidateEncoding(part) : null;
        bool resource = part is not TextPart || part.IsAttachment || part.FileName != null || (!root && part.ContentId != null);
        string digest;
        if (resource)
        {
            using var input = part.Content.Open();
            long? declared = part.ContentDisposition?.Size;
            digest = HashResource(input, out long length);
            string? mismatch = declared is long size && size != length ? SizeFailure(size, length) : null;
            if (audit == null && mismatch != null) throw new Rejected(RecoveryIssue.MissingPart, mismatch);
            audit?.Observe(part, declared, length, mismatch, validated);
        }
        else
        {
            var text = ((TextPart)part).Text.ReplaceLineEndings("\n");
            if (text.Length == 0) throw new Rejected(RecoveryIssue.InvalidData);
            digest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        }
        yield return new NativeLeaf(resource, part.ContentType.MimeType, part.FileName, part.ContentId, digest);
    }

    private static string HashResource(Stream input, out long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        length = 0;
        int n;
        while ((n = input.Read(buffer)) != 0)
        {
            length += n;
            hash.AppendData(buffer[..n]);
        }
        if (length == 0) throw new Rejected(RecoveryIssue.InvalidData);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
