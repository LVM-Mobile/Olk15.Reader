using Olk15.Profile;
using Xunit;

namespace Olk15.Reader.Tests;

public class LiveProfileTests
{
    private static ProfileRecord Source(long[]? chain)
    {
        var record = new ProfileRecord(42, 1, 11, "Messages/42.olk15Message", "id@test", false, chain)
        {
            PartiallyDownloaded = false, SentUnixSeconds = 100, NativeSources = 1, MessageSize = 512
        };
        record.Files.Add((Olk15Kind.MessageSource, "Message%20Sources/42.olk15MsgSource", "01"));
        return record;
    }

    [Fact]
    public void RemountRequiresOneCompleteDeviceTransitionAndExactFileMetadata()
    {
        var a = new LiveFiles.FileStamp("Messages/a", 7, 42, 500, 101, 2, 102, 3);
        var b = a with { Path = "Attachments/b", Inode = 43 };
        var current = a with { Device = 8 };
        var other = b with { Device = 8 };
        Assert.True(LiveFiles.DeviceOnlyChange([a, b], [current, other], 8));
        var scan = new LiveProfile.CatalogRow(Source([11]), "hash", [a, b]) { CatalogIdentity = (8, 10) };
        Assert.True(scan.MatchesVerifiedFiles([current, other]));
        Assert.False((scan with { Files = [current, other] }).MatchesVerifiedFiles([a, b]));
        Assert.False(LiveFiles.DeviceOnlyChange([], [], 8));
        Assert.False(LiveFiles.DeviceOnlyChange([a], [a], 7));
        Assert.False(LiveFiles.DeviceOnlyChange([a], [current], 9));
        Assert.False(LiveFiles.DeviceOnlyChange([a, b], [current], 8));
        Assert.False(LiveFiles.DeviceOnlyChange([a, b], [other, current], 8));
        Assert.False(LiveFiles.DeviceOnlyChange([a, other], [current, other], 8));
        Assert.False(LiveFiles.DeviceOnlyChange([a, b], [current, b], 8));
        foreach (var changed in new[] {
            current with { Path = "Messages/B" }, current with { Inode = 99 },
            current with { Length = 501 }, current with { MTime = 102 },
            current with { MTimeNs = 3 }, current with { CTime = 103 },
            current with { CTimeNs = 4 }
        })
            Assert.False(LiveFiles.DeviceOnlyChange([a], [changed], 8));
    }

    [Fact]
    public void PreservesBothCatalogFingerprintsAcrossTheAssemblyMove()
    {
        var record = Source([10, 11]);
        const string current = "CDD61E9C2E9A205C5E97F69507EEB30175150DAE32A20FCC50DBD7800314C45A";
        const string legacy = "23EF78A3AA5BE90F0DC60171C27FD714CAA6C3253B7B4F8491E1606F29A4469E";
        Assert.Equal(current, LiveProfile.Fingerprint(record));
        Assert.True(LiveProfile.MatchesLegacy(record, legacy));
        Assert.NotEqual(current, LiveProfile.Fingerprint(Source([11])));
        record.PartiallyDownloaded = true;
        Assert.NotEqual(current, LiveProfile.Fingerprint(record));
        Assert.False(LiveProfile.MatchesLegacy(record, legacy));
    }

    [Fact]
    public void LiveEligibilityRequiresResolvedOwnershipAndFolder()
    {
        using var profile = new LiveProfile("Data/Outlook.sqlite", 1, true, true, "index.blocks");
        using var other = new LiveProfile("Data/Outlook.sqlite", 2, true, true, "other.blocks");
        var record = Source([10, 11]);
        Assert.True(profile.Eligible(record));
        Assert.False(other.Eligible(record));
        Assert.False(profile.Eligible(Source(null)));
        record.PartiallyDownloaded = true;
        Assert.False(profile.Eligible(record));
        Assert.True(profile.Read(record, null).Result.Mime.IsEmpty);
        record.PartiallyDownloaded = false;
        record.Ambiguous = true;
        Assert.False(profile.Eligible(record));
    }

    [Fact]
    public void CachePublicationRequiresOptInAndExplicitDownloadEvidence()
    {
        using var native = new LiveProfile("Data/Outlook.sqlite", 1, true, false, "index.blocks");
        using var cache = new LiveProfile("Data/Outlook.sqlite", 1, true, true, "index.blocks");
        var record = Source([10, 11]);
        record.Files.Clear();
        record.NativeSources = 0;
        Assert.False(native.Eligible(record));
        Assert.True(cache.Eligible(record));
        record.PartiallyDownloaded = null;
        Assert.False(cache.Eligible(record));
    }
}
