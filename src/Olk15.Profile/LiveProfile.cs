using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MimeKit;

namespace Olk15.Profile;

/// <summary>One classic macOS profile and account. Keep the discovery database outside the source tree.</summary>
public sealed class LiveProfile(string catalog, long account, bool rebuild, bool verifiedCache, string inventoryPath) : IDisposable
{
    public void Dispose() => discovery.Dispose();

    private readonly string root = Path.GetDirectoryName(catalog)!;
    private readonly AttachmentDiscovery discovery = new(Path.GetDirectoryName(catalog)!, inventoryPath);
    public bool DiscoveryCompleted => discovery.Completed;
    public bool DiscoveryCurrent => discovery.IsCurrent;

    public sealed record CatalogRow(ProfileRecord Record, string Hash, LiveFiles.FileStamp[] Files)
    {
        internal (int Device, ulong Inode)? CatalogIdentity { get; init; }

        // A background scan may have copied old stamps just before a foreground
        // read verified the message on the current mount. Keep that newer binding.
        public bool MatchesVerifiedFiles(LiveFiles.FileStamp[] verified) =>
            Files.SequenceEqual(verified) ||
            CatalogIdentity is { } captured && LiveFiles.DeviceOnlyChange(Files, verified, captured.Device);
    }
    public static bool MatchesLegacy(ProfileRecord record, string hash) => Fingerprint(record, true) == hash;

    public async Task<List<CatalogRow>> ReadCatalogAsync(CancellationToken token = default)
    {
        var timer = Stopwatch.StartNew();
        var identity = LiveFiles.Identity(catalog);
        using var snapshot = await MacCatalogCapture.CreateAsync(catalog, token);
        if (identity != LiveFiles.Identity(catalog))
            throw new IOException("Catalog replaced during capture.");
        Console.Error.WriteLine($"Catalog capture completed in {timer.ElapsedMilliseconds}ms");
        timer.Restart();
        var selected = ProfileCatalog.Probe(snapshot.DatabasePath, token).Accounts.SingleOrDefault(a => a.AccountId == account);
        var source = verifiedCache ? ProfileCatalog.ReadInventory(snapshot.DatabasePath, account, token)
            : ProfileCatalog.Read(snapshot.DatabasePath, account, token);
        var rows = source.Select(record => new CatalogRow(record, Fingerprint(record), []) { CatalogIdentity = identity }).ToList();
        if (selected == null || rows.Count != selected.Messages || rows.Select(r => r.Record.RecordId).Distinct().Count() != rows.Count) throw new InvalidDataException("Incomplete catalog scan.");
        Console.Error.WriteLine($"Catalog query completed in {timer.ElapsedMilliseconds}ms, rows={rows.Count} references={rows.Sum(r => r.Record.Files.Count)}");
        return rows;
    }

    // The persisted catalog digest depends on JSON field names, order and nulls.
    internal static string Fingerprint(ProfileRecord record, bool legacy = false) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            record.RecordId, record.AccountId, record.FolderId, record.FolderChain, record.CachePath,
            record.InternetId, MessageSize = legacy || record.NativeSources == 0 ? record.MessageSize : null, record.HasAttachments, record.PartiallyDownloaded,
            record.SentUnixSeconds, record.NativeSources, record.DetachedParts, record.Ambiguous,
            From = legacy || record.NativeSources == 0 ? record.CacheAddresses?.From : null,
            To = legacy || record.NativeSources == 0 ? record.CacheAddresses?.To : null,
            Cc = legacy || record.NativeSources == 0 ? record.CacheAddresses?.Cc : null,
            Files = record.Files.Select(file => new { file.Kind, file.Path, file.BlockId })
        })));

    public bool Eligible(ProfileRecord record) =>
        record.AccountId == account && !record.Ambiguous && record.FolderChain != null && record.CachePath != null &&
        record.Files.Count <= 4096 && record.PartiallyDownloaded != true &&
        (record.NativeSources == 1 || verifiedCache && record.PartiallyDownloaded == false &&
            record.HasAttachments != null && record.SentUnixSeconds != null);

    public sealed record Attempt(RecoveryResult Result, LiveFiles.FileStamp[]? Files, bool Relocated,
        bool DiscoveryPending, long Elapsed, bool Timeout = false)
    {
        // The relay must recheck these exact device-inclusive stamps at commit.
        public LiveFiles.FileStamp[]? RemountedCandidates { get; internal init; }
        public static Attempt TimedOut(TimeSpan budget) =>
            new(new(RecoveryIssue.Inaccessible), null, false, false, (long)budget.TotalMilliseconds, true);
    }

    public Attempt Read(ProfileRecord record, LiveFiles.FileStamp[]? expectedCandidates) =>
        ReadCore(record, expectedCandidates, null);

    /// <summary>First binding only. A matching catalog may revalidate a device-only change.</summary>
    public Attempt ReadPending(CatalogRow row, string savedHash, LiveFiles.FileStamp[] expectedCandidates) =>
        ReadCore(row.Record, expectedCandidates, row.Hash == savedHash ? row.CatalogIdentity : null);

    private Attempt ReadCore(ProfileRecord record, LiveFiles.FileStamp[]? expectedCandidates,
        (int Device, ulong Inode)? identity)
    {
        if (!Eligible(record)) return new(new(RecoveryIssue.Ambiguous), null, false, false, 0);
        var timer = Stopwatch.StartNew();
        bool relocated = false, waiting = false;
        AttachmentIndex Lookup()
        {
            waiting = true;
            var index = discovery.Get();
            waiting = false;
            relocated = true;
            return index;
        }
        try
        {
            LiveFiles.FileStamp[]? remounted = null;
            if (expectedCandidates != null)
            {
                var current = LiveFiles.Candidates(root, record);
                if (!current.SequenceEqual(expectedCandidates))
                {
                    if (identity is not { } captured || current.Length != record.Files.Count + 1 ||
                        !LiveFiles.DeviceOnlyChange(expectedCandidates, current, captured.Device) ||
                        LiveFiles.Identity(catalog) != captured)
                        return new(new(RecoveryIssue.Changed), null, false, false, timer.ElapsedMilliseconds);
                    remounted = current;
                }
            }
            LiveFiles.FileStamp[]? files;
            RecoveryResult result;
            if (record.NativeSources == 0)
            {
                result = LiveFiles.RecoverCache(root, record, null, out var stamp, Lookup);
                files = stamp?.RelativeTo(root);
            }
            else result = LiveFiles.Recover(root, record, rebuild, out files, onMissingAttachment: Lookup);
            if (remounted != null && result.Issue == RecoveryIssue.None &&
                (relocated || files == null || files.Length != remounted.Length ||
                 !files.ToHashSet().SetEquals(remounted) || LiveFiles.Identity(catalog) != identity))
                return new(new(RecoveryIssue.Changed), null, false, false, timer.ElapsedMilliseconds);
            return new(result, files, relocated, waiting, timer.ElapsedMilliseconds)
                { RemountedCandidates = remounted };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or TimeoutException)
        {
            if (e is TimeoutException) return new(new(RecoveryIssue.Inaccessible), null, false, false, timer.ElapsedMilliseconds, true);
            var issue = e is FormatException or InvalidDataException ? RecoveryIssue.InvalidData : RecoveryIssue.Inaccessible;
            return new(new(issue), null, false, waiting, timer.ElapsedMilliseconds);
        }
    }

    public static DateTimeOffset MessageDate(RecoveryResult result, bool cached)
    {
        if (cached) return result.CacheDate;
        using var input = new MemoryStream(result.Mime.ToArray(), writable: false);
        using var message = MimeMessage.Load(input);
        return message.Date;
    }

    public static (string Json, bool Complete) Inventory(string root, string catalogPath, long? accountId,
        CancellationToken token, bool progress, bool nestedTrial)
    {
        var report = RecoveryInventory.Scan(root, catalogPath, accountId, token, progress, nestedTrial);
        return (JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            report.StructureReasonsComplete);
    }
}
