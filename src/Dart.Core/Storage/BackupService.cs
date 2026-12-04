using System.Security.Cryptography;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;

namespace Dart.Core.Storage;

public sealed class BackupService
{
    public const long MaxBackupBytes = 64L * 1024 * 1024;
    private static readonly TimeSpan TokenTtl = TimeSpan.FromMinutes(10);

    private readonly AppStore _store;
    private readonly ProfileHistoryStore _history;
    private readonly Lock _gate = new();
    private StagedBackupSelection? _selection;

    private sealed record StagedBackupSelection(
        string Token,
        string FilePath,
        string Digest,
        DateTimeOffset ExpiresAt);

    public BackupService(AppStore store, ProfileHistoryStore history)
    {
        _store = store;
        _history = history;
    }

    public string ExportBackup(string destinationPath)
    {
        var doc = new BackupDocument
        {
            Kind = "dart-network-control-backup",
            SchemaVersion = 1,
            AppVersion = AppConstants.AppVersion,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
            Data = _store.ExportSnapshot()
        };
        FileUtils.WriteStreamAtomic(destinationPath, fs =>
            JsonSerializer.Serialize(fs, doc, DartJsonContext.Default.BackupDocument));
        return destinationPath;
    }

    public BackupSummary SelectBackupFile(string filePath)
    {
        var (doc, digest) = LoadAndValidateBackup(filePath);
        var token = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            _selection = new StagedBackupSelection(token, filePath, digest, DateTimeOffset.UtcNow + TokenTtl);
        }

        return new BackupSummary
        {
            Token = token,
            FileName = Path.GetFileName(filePath),
            FilePath = filePath,
            AppVersion = doc.AppVersion,
            CreatedAt = doc.CreatedAt,
            Configs = doc.Data.Subscriptions.Count,
            Nodes = doc.Data.Subscriptions.Sum(s => s.Nodes.Count) + (doc.Data.CustomNodes?.Count ?? 0),
            CustomNodes = doc.Data.CustomNodes?.Count ?? 0,
            Providers = doc.Data.Subscriptions.Sum(s => s.ClashProxyProviders.Count),
            RemoteRules = doc.Data.CustomRuleSets.Count,
            LocalRules = doc.Data.LocalRules.Count,
            CoreType = AppConstants.NormalizeCoreType(doc.Data.Settings?.CoreType)
        };
    }

    public void RestoreSelectedBackup(string token)
    {
        StagedBackupSelection sel;
        lock (_gate)
        {
            if (_selection == null || !string.Equals(_selection.Token, token, StringComparison.Ordinal))
                throw new InvalidOperationException("Backup selection token is invalid.");
            if (DateTimeOffset.UtcNow > _selection.ExpiresAt)
            {
                _selection = null;
                throw new InvalidOperationException("Backup selection expired. Please select the backup file again.");
            }
            sel = _selection;
            _selection = null;
        }

        var (doc, digest) = LoadAndValidateBackup(sel.FilePath);
        if (!string.Equals(digest, sel.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Backup file changed on disk after selection. Aborting restore.");

        var before = _store.ExportSnapshot();
        var nextIds = doc.Data.Subscriptions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var existing in before.Subscriptions)
        {
            if (nextIds.Contains(existing.Id))
                _history.Save(existing);
        }

        try
        {
            _store.ReplaceSnapshot(doc.Data);
        }
        catch
        {
            _store.ReplaceSnapshot(before);
            throw;
        }
    }

    public static (BackupDocument Document, string Digest) LoadAndValidateBackup(string filePath)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException("Backup file does not exist.", filePath);
        if (info.Length > MaxBackupBytes)
            throw new InvalidDataException("Backup file exceeds maximum 64 MB size.");

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        var digest = Convert.ToHexStringLower(SHA256.HashData(fs));
        fs.Position = 0;
        var doc = JsonSerializer.Deserialize(fs, DartJsonContext.Default.BackupDocument)
            ?? throw new InvalidDataException("Invalid backup JSON document.");

        if (!string.Equals(doc.Kind, "dart-network-control-backup", StringComparison.Ordinal) || doc.SchemaVersion != 1)
            throw new InvalidDataException("Unsupported backup document kind or schemaVersion.");
        if (doc.Data == null)
            throw new InvalidDataException("Backup document is missing data section.");

        var data = doc.Data;
        if (data.Subscriptions == null || data.CustomRuleSets == null || data.LocalRules == null)
            throw new InvalidDataException("Backup document is missing required collections.");
        if (data.Subscriptions.Any(static s => s == null))
            throw new InvalidDataException("Backup contains null subscription entries.");
        if (data.CustomRuleSets.Any(static c => c == null))
            throw new InvalidDataException("Backup contains null custom rule-set entries.");
        if (data.LocalRules.Any(static r => r == null))
            throw new InvalidDataException("Backup contains null local rule entries.");

        if (data.Subscriptions.Count > 500)
            throw new InvalidDataException("Backup exceeds maximum subscription count (500).");
        if (data.CustomRuleSets.Count > 2000)
            throw new InvalidDataException("Backup exceeds maximum remote rule-set count (2000).");
        if (data.LocalRules.Count > 10000)
            throw new InvalidDataException("Backup exceeds maximum local rule count (10000).");

        EnsureUniqueIds(data.Subscriptions.Select(s => s.Id), "subscription");
        EnsureUniqueIds(data.CustomRuleSets.Select(c => c.Id), "custom rule-set");
        EnsureUniqueIds(data.LocalRules.Select(r => r.Id), "local rule");

        var totalNodes = 0;
        var totalProviders = 0;
        foreach (var sub in data.Subscriptions)
        {
            sub.Nodes ??= [];
            sub.PolicyGroups ??= [];
            sub.ClashRules ??= [];
            sub.ClashRuleProviders ??= new(StringComparer.Ordinal);
            sub.ClashProxyProviders ??= new(StringComparer.Ordinal);
            sub.ClashHosts ??= new(StringComparer.Ordinal);
            sub.FallbackNodes = AppStore.SanitizeFallbackNodes(sub.FallbackNodes);
            if (sub.Nodes.Any(static n => n == null))
                throw new InvalidDataException($"Backup subscription '{sub.Name}' contains null proxy nodes.");

            totalNodes += sub.Nodes.Count;
            totalProviders += sub.ClashProxyProviders.Count;
            if (totalNodes > 100_000)
                throw new InvalidDataException("Backup exceeds maximum total proxy nodes (100,000).");
            if (totalProviders > 10_000)
                throw new InvalidDataException("Backup exceeds maximum total proxy providers (10,000).");

            var normalizedProviders = ProxyProviderValidator.NormalizeProxyProviders(sub.ClashProxyProviders);
            if (normalizedProviders.Count != sub.ClashProxyProviders.Count)
                throw new InvalidDataException($"Backup subscription '{sub.Name}' contains malformed proxy providers.");
        }

        foreach (var crs in data.CustomRuleSets)
            crs.Rules ??= [];

        foreach (var lr in data.LocalRules)
            LocalRulesEngine.ValidateAndNormalize(lr);

        data.CustomNodes ??= [];
        if (data.CustomNodes.Any(static c => c == null))
            throw new InvalidDataException("Backup contains null custom node entries.");
        if (data.CustomNodes.Count > 2000)
            throw new InvalidDataException("Backup exceeds maximum custom node count (2000).");
        EnsureUniqueIds(data.CustomNodes.Select(c => c.Id), "custom node");
        foreach (var cn in data.CustomNodes)
            AppStore.ValidateAndNormalizeCustomNode(cn);

        data.Settings ??= new AppSettings();
        data.Settings.CoreType = AppConstants.NormalizeCoreType(data.Settings.CoreType);
        AppStore.ValidateSettingsCandidate(data.Settings);

        return (doc, digest);
    }

    private static void EnsureUniqueIds(IEnumerable<string> ids, string label)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || !seen.Add(id))
                throw new InvalidDataException($"Backup contains missing, oversized, or duplicate {label} ID.");
        }
    }
}
