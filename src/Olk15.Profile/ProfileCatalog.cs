using Microsoft.Data.Sqlite;
using Olk15.Reader;

namespace Olk15.Profile;

public sealed record AccountSummary(long? AccountId, long Messages, long Folders);

public sealed record ProfileSummary(IReadOnlyList<AccountSummary> Accounts, long Blocks,
    long UnlinkedToMail, long OwnershipLinks);

public sealed class ProfileRecord
{
    internal ProfileRecord(long id, long account, long folder, string? path, string? internetId,
        bool? hasAttachments, IReadOnlyList<long>? hierarchy)
    {
        RecordId = id;
        AccountId = account;
        FolderId = folder;
        CachePath = path;
        InternetId = internetId;
        HasAttachments = hasAttachments;
        FolderChain = hierarchy;
    }

    public long RecordId { get; }
    public long AccountId { get; }
    public long FolderId { get; }
    public IReadOnlyList<long>? FolderChain { get; }
    public bool? HasAttachments { get; }
    public int NativeSources { get; internal set; }
    public int DetachedParts { get; internal set; }
    public bool HasCacheLink => CachePath != null;
    public bool Ambiguous { get; internal set; }
    internal string? CachePath { get; }
    internal string? InternetId { get; }
    internal List<(Olk15Kind Kind, string Path, string BlockId)> Files { get; } = [];
}

/// <summary>Reads trusted, static classic catalogs. Does not follow catalog paths.</summary>
public static class ProfileCatalog
{
    private const int Source = 0x4D537263;
    private const int Attachment = 0x41747463;

    private static SqliteConnection Open(string path)
    {
        var db = Olk15Catalog.CreateSnapshotConnection(path);
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                PRAGMA trusted_schema=OFF;
                PRAGMA query_only=ON;
                PRAGMA temp_store=MEMORY;
                SELECT count(*) FROM pragma_table_list WHERE schema='main' AND type='table'
                  AND name IN ('Mail','Folders','Blocks','Mail_OwnedBlocks')
                """;
            if ((long)cmd.ExecuteScalar()! != 4)
                throw new InvalidDataException("Unsupported classic catalog tables.");
            cmd.CommandText = """
                SELECT m.Record_RecordID, m.Record_AccountUID, m.Record_FolderID, m.PathToDataFile,
                  m.Message_MessageID, m.Message_HasAttachment, f.Record_RecordID, f.Record_AccountUID,
                  f.Folder_ParentID, o.Record_RecordID, o.BlockID, o.BlockTag, b.BlockID, b.BlockTag,
                  b.PathToDataFile FROM Mail m, Folders f, Mail_OwnedBlocks o, Blocks b LIMIT 0
                """;
            cmd.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public static ProfileSummary Probe(string databasePath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var db = Open(databasePath);
        using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Record_AccountUID, count(*), count(DISTINCT Record_FolderID)
            FROM Mail GROUP BY Record_AccountUID ORDER BY Record_AccountUID
            """;
        List<AccountSummary> accounts = [];
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
                accounts.Add(new(rows.IsDBNull(0) ? null : rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2)));
        cmd.CommandText = """
            SELECT (SELECT count(*) FROM Blocks),
              (SELECT count(*) FROM Blocks WHERE BlockID NOT IN
                (SELECT BlockID FROM Mail_OwnedBlocks WHERE BlockID IS NOT NULL)),
              (SELECT count(*) FROM Mail_OwnedBlocks)
            """;
        using var counts = cmd.ExecuteReader();
        counts.Read();
        return new(accounts, counts.GetInt64(0), counts.GetInt64(1), counts.GetInt64(2));
    }

    public static IEnumerable<ProfileRecord> Read(string databasePath, long accountId,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var db = Open(databasePath);
        using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.CommandText = """
            SELECT Record_RecordID, Folder_ParentID FROM Folders WHERE Record_AccountUID=$account
            """;
        Dictionary<long, long?> parents = [];
        using (var folders = cmd.ExecuteReader())
            while (folders.Read())
                parents.Add(folders.GetInt64(0), folders.IsDBNull(1) ? null : folders.GetInt64(1));

        // Count ownership across ALL accounts before narrowing to the selected account.
        cmd.CommandText = """
            WITH owners AS (SELECT BlockID, count(*) AS n FROM Mail_OwnedBlocks GROUP BY BlockID),
                 paths AS (SELECT PathToDataFile, count(*) AS n FROM Blocks GROUP BY PathToDataFile),
                 ids AS (SELECT BlockID, count(*) AS n FROM Blocks GROUP BY BlockID),
                 records AS (SELECT Record_RecordID, count(*) AS n FROM Mail GROUP BY Record_RecordID)
            SELECT m.Record_RecordID, m.Record_FolderID, m.PathToDataFile,
              m.Message_MessageID, m.Message_HasAttachment, o.Record_RecordID, o.BlockTag,
              b.BlockTag, b.PathToDataFile, owners.n, paths.n, ids.n, records.n, hex(o.BlockID)
            FROM Mail m LEFT JOIN Mail_OwnedBlocks o ON m.Record_RecordID=o.Record_RecordID
              LEFT JOIN Blocks b ON o.BlockID=b.BlockID
              LEFT JOIN owners ON o.BlockID=owners.BlockID
              LEFT JOIN paths ON b.PathToDataFile=paths.PathToDataFile
              LEFT JOIN ids ON b.BlockID=ids.BlockID
              LEFT JOIN records ON m.Record_RecordID=records.Record_RecordID
            WHERE m.Record_AccountUID=$account
            ORDER BY m.Record_RecordID, o.BlockTag, o.BlockID
            """;
        using var rows = cmd.ExecuteReader();
        ProfileRecord? current = null;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            long id = rows.GetInt64(0);
            if (current?.RecordId != id)
            {
                if (current != null) yield return current;
                long folder = rows.IsDBNull(1) ? 0 : rows.GetInt64(1);
                current = new(id, accountId, folder, rows.IsDBNull(2) ? null : rows.GetString(2),
                    rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetBoolean(4),
                    rows.IsDBNull(1) ? null : Hierarchy(folder, parents));
            }
            if (rows.GetInt64(12) != 1) current.Ambiguous = true;
            if (rows.IsDBNull(5)) continue;
            if (rows.IsDBNull(6) || rows.IsDBNull(7) || rows.IsDBNull(8) ||
                rows.GetInt64(6) != rows.GetInt64(7) || rows.GetInt64(9) != 1 || rows.GetInt64(10) != 1 ||
                rows.GetInt64(11) != 1)
            {
                current.Ambiguous = true;
                continue;
            }
            switch (rows.GetInt64(6))
            {
                case Source:
                    if (++current.NativeSources > 1) current.Ambiguous = true;
                    current.Files.Add((Olk15Kind.MessageSource, rows.GetString(8), rows.GetString(13)));
                    break;
                case Attachment:
                    current.DetachedParts++;
                    current.Files.Add((Olk15Kind.Attachment, rows.GetString(8), rows.GetString(13)));
                    break;
                default:
                    current.Ambiguous = true;
                    break;
            }
        }
        token.ThrowIfCancellationRequested();
        if (current != null) yield return current;
    }

    private static long[]? Hierarchy(long id, Dictionary<long, long?> parents)
    {
        var chain = new Stack<long>();
        HashSet<long> seen = [];
        while (id > 0)
        {
            if (!seen.Add(id) || !parents.TryGetValue(id, out var parent)) return null;
            chain.Push(id);
            if (parent == null) break;
            id = parent.Value;
        }
        return chain.Count == 0 ? null : chain.ToArray();
    }
}
