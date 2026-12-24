#:property TargetFramework=net10.0
#:property PublishAot=false
#:project ../src/Olk15.Profile/Olk15.Profile.csproj

using System.Text.Json;
using Olk15.Profile;

if (args is not (["probe" or "live-probe", _] or ["inventory" or "verify", _, _]))
{
    Console.Error.WriteLine("Usage: profile.cs -- probe|live-probe CATALOG  or  inventory|verify CATALOG ACCOUNT_ID");
    return 1;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    var token = stop.Token;
    using var capture = args[0] == "live-probe" ? await MacCatalogCapture.CreateAsync(args[1], token) : null;
    string catalog = capture?.DatabasePath ?? Path.GetFullPath(args[1]);
    var summary = ProfileCatalog.Probe(catalog, token);
    if (args.Length == 2)
    {
        Console.WriteLine(JsonSerializer.Serialize(summary));
        return summary.Accounts.Count == 0 ? 2 : 0;
    }
    if (!long.TryParse(args[2], out var account) ||
        summary.Accounts.SingleOrDefault(a => a.AccountId == account) is not { } selected)
        throw new ArgumentException("Select an existing account.");
    long rows = 0, sources = 0, detached = 0, unresolved = 0;
    Dictionary<string, long> results = [], files = [], partFailures = [], unsupported = [];
    foreach (var record in ProfileCatalog.Read(catalog, account, token))
    {
        rows++;
        sources += record.NativeSources;
        detached += record.DetachedParts;
        if (record.Ambiguous || record.FolderChain == null) unresolved++;
        if (args[0] != "verify") continue;
        if (!record.Ambiguous)
        {
            foreach (var file in ProfileRecovery.InspectFiles(Path.GetDirectoryName(catalog)!, record, token))
            {
                string status = $"{file.Kind}.{(file.Issue == RecoveryIssue.None ? "Parsed" : file.Issue.ToString())}";
                files[status] = files.GetValueOrDefault(status) + 1;
            }
        }
        var result = ProfileRecovery.ReadOffline(Path.GetDirectoryName(catalog)!, record, true, token: token);
        if (result.FailureDetail is { } detail)
            partFailures[detail] = partFailures.GetValueOrDefault(detail) + 1;
        if (result.Issue == RecoveryIssue.UnsupportedStructure)
        {
            string reason = result.StructureReason ?? "Unclassified";
            unsupported[reason] = unsupported.GetValueOrDefault(reason) + 1;
        }
        string key = result.Issue != RecoveryIssue.None ? result.Issue.ToString() :
            result.Reconstructed ? "Reconstructed" : "Stored";
        results[key] = results.GetValueOrDefault(key) + 1;
    }
    bool complete = rows == selected.Messages;
    Console.WriteLine(JsonSerializer.Serialize(new { rows, sources, detached, unresolved, scanComplete = complete, files, results, partFailures, unsupported }));
    return complete && unresolved == 0 && (args[0] != "verify" ||
        results.GetValueOrDefault("Stored") + results.GetValueOrDefault("Reconstructed") == rows) ? 0 : 2;
}
catch (OperationCanceledException) { return 130; }
catch (Exception ex)
{
    Console.Error.WriteLine(stop.IsCancellationRequested ? "Cancelled" : ex.GetType().Name);
    return stop.IsCancellationRequested ? 130 : 1;
}
