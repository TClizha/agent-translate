using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgyTranslate.Models;
using Microsoft.Data.Sqlite;

namespace AgyTranslate.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public bool IsPortableMode { get; }
    public string DataDirectory { get; }
    public string ProvidersDirectory { get; }
    public string SettingsPath { get; }
    public string ModelCachePath { get; }
    public string DatabasePath { get; }
    public string ThumbnailsDirectory { get; }
    public string WorkspaceRoot { get; }
    public ProviderRegistry Registry { get; }

    public AppSettings Current { get; private set; }

    public SettingsService(string? dataDirectoryOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(dataDirectoryOverride))
        {
            IsPortableMode = false;
            DataDirectory = dataDirectoryOverride;
        }
        else if (File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag")))
        {
            IsPortableMode = true;
            DataDirectory = Path.Combine(AppContext.BaseDirectory, "data");
        }
        else
        {
            IsPortableMode = false;
            DataDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentTranslate");
            MigrateLegacyDataIfNeeded(DataDirectory);
        }

        Directory.CreateDirectory(DataDirectory);

        ProvidersDirectory = Path.Combine(DataDirectory, "providers");
        SettingsPath = Path.Combine(DataDirectory, "settings.json");
        ModelCachePath = Path.Combine(DataDirectory, "model-cache.json");
        DatabasePath = Path.Combine(DataDirectory, "history.db");
        ThumbnailsDirectory = Path.Combine(DataDirectory, "thumbnails");
        Directory.CreateDirectory(ThumbnailsDirectory);

        Registry = new ProviderRegistry(ProvidersDirectory);
        WorkspaceRoot = ResolveWorkspaceRoot(DataDirectory);
        Current = Load();
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    var migrated = loaded.MigrateLegacyV1FieldsIfNeeded();
                    NormalizeDefaults(loaded);
                    loaded.InitializeRuntimeFromDefaults();
                    if (migrated) Save(loaded);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config
        }

        var fresh = new AppSettings();
        // Prefer officially open-source-permitted Codex when present; fall back to Antigravity only if Codex is absent & agy is present
        var codexDef = Registry.GetById("codex");
        var agyDef = Registry.GetById("antigravity");
        var hasCodex = codexDef != null && ProviderRegistry.ResolveBinaryPath(codexDef, new ProviderUserSettings()) != null;
        var hasAgy = agyDef != null && ProviderRegistry.ResolveBinaryPath(agyDef, new ProviderUserSettings()) != null;
        fresh.DefaultProviderId = hasCodex || !hasAgy ? "codex" : "antigravity";
        NormalizeDefaults(fresh);
        fresh.InitializeRuntimeFromDefaults();
        Save(fresh);
        return fresh;
    }

    public void Save(AppSettings? settings = null)
    {
        if (settings != null) Current = settings;
        var json = JsonSerializer.Serialize(Current, JsonOptions);
        var tmpPath = SettingsPath + ".tmp";
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, SettingsPath, overwrite: true);
    }

    public ModelCatalog? LoadCachedCatalog(string providerId)
    {
        try
        {
            if (!File.Exists(ModelCachePath)) return null;
            var json = File.ReadAllText(ModelCachePath);
            var rawMap = JsonSerializer.Deserialize<Dictionary<string, ModelCatalog>>(json, JsonOptions);
            if (rawMap == null) return null;

            foreach (var (key, catalog) in rawMap)
            {
                if (string.Equals(ModelCatalog.NormalizeLegacyProviderId(key), providerId, StringComparison.OrdinalIgnoreCase)
                    && catalog.Models.Count > 0)
                {
                    return string.IsNullOrWhiteSpace(catalog.ProviderId)
                        ? catalog with { ProviderId = providerId }
                        : catalog;
                }
            }
        }
        catch
        {
            // Ignore corrupted cache file
        }
        return null;
    }

    public void SaveCachedCatalog(ModelCatalog catalog)
    {
        try
        {
            var map = new Dictionary<string, ModelCatalog>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(ModelCachePath))
            {
                var existing = File.ReadAllText(ModelCachePath);
                var parsed = JsonSerializer.Deserialize<Dictionary<string, ModelCatalog>>(existing, JsonOptions);
                if (parsed != null)
                {
                    foreach (var (k, v) in parsed)
                    {
                        var normKey = ModelCatalog.NormalizeLegacyProviderId(k);
                        map[normKey] = string.IsNullOrWhiteSpace(v.ProviderId) ? v with { ProviderId = normKey } : v;
                    }
                }
            }

            map[catalog.ProviderId] = catalog;
            var tmpPath = ModelCachePath + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(map, JsonOptions));
            File.Move(tmpPath, ModelCachePath, overwrite: true);
        }
        catch
        {
            // Best-effort cache write
        }
    }

    public string? ResolveProviderBinary(string providerId)
    {
        var def = Registry.GetById(providerId);
        if (def == null) return null;
        var cfg = Current.GetOrCreateProvider(def.Id, Registry.IsProviderEnabled(def, Current));
        return ProviderRegistry.ResolveBinaryPath(def, cfg);
    }

    private void NormalizeDefaults(AppSettings s)
    {
        if (s.CacheRetentionDays < 1) s.CacheRetentionDays = 30;
        if (s.MaxTurnsPerSession < 2) s.MaxTurnsPerSession = 10;
        if (s.SessionIdleResetMinutes < 1) s.SessionIdleResetMinutes = 5;
        if (s.InactiveEngineIdleDisposeMinutes < 2) s.InactiveEngineIdleDisposeMinutes = 15;
        if (string.IsNullOrWhiteSpace(s.TargetLanguage)) s.TargetLanguage = "Simplified Chinese";
        if (string.IsNullOrWhiteSpace(s.TextHotkey)) s.TextHotkey = "Alt+Q";
        if (string.IsNullOrWhiteSpace(s.ScreenshotHotkey)) s.ScreenshotHotkey = "Alt+W";

        // Ensure all built-in Antigravity defaults exist for fresh installs
        var agy = s.GetOrCreateProvider("antigravity", defaultEnabled: true);
        if (string.IsNullOrWhiteSpace(agy.GetOption("agentName")))
            agy.SetOption("agentName", "translator");
        if (string.IsNullOrWhiteSpace(agy.DefaultEffort))
            agy.DefaultEffort = "low";

        if (string.IsNullOrWhiteSpace(s.DefaultProviderId) || Registry.GetById(s.DefaultProviderId) == null)
        {
            s.DefaultProviderId = Registry.GetEnabledProviders(s).FirstOrDefault(p => p.Id == "codex")?.Id
                ?? Registry.GetEnabledProviders(s).FirstOrDefault()?.Id
                ?? "codex";
        }
    }

    private enum LegacyDbCheckState
    {
        ConfirmedEmpty,
        ConfirmedNonEmpty,
        UnreadableOrUnknown
    }

    private static void MigrateLegacyDataIfNeeded(string targetDir)
    {
        var markerPath = Path.Combine(targetDir, ".migrated-from-legacy");
        var inProgressPath = Path.Combine(targetDir, ".migrating-from-legacy");
        var tmpDb = Path.Combine(targetDir, "history.db.migrating");
        try
        {
            if (File.Exists(markerPath)) return;

            var legacyDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgyTranslate");
            if (!Directory.Exists(legacyDir)) return;

            var dstSettings = Path.Combine(targetDir, "settings.json");
            var dstDb = Path.Combine(targetDir, "history.db");
            var isRetry = File.Exists(inProgressPath);

            var dstDbState = File.Exists(dstDb) ? CheckHistoryDbState(dstDb) : LegacyDbCheckState.ConfirmedEmpty;

            // Abort automatic replacement if target DB is unreadable/locked/corrupt (never destroy user data, B6)
            if (File.Exists(dstDb) && dstDbState == LegacyDbCheckState.UnreadableOrUnknown)
                return;

            // Skip if target already has active non-empty history
            if (!isRetry && File.Exists(dstSettings) && dstDbState == LegacyDbCheckState.ConfirmedNonEmpty)
                return;

            Directory.CreateDirectory(targetDir);
            File.WriteAllText(inProgressPath, DateTimeOffset.UtcNow.ToString("O"));

            // 1. Copy thumbnails first (skip reparse points)
            var legacyThumbs = Path.Combine(legacyDir, "thumbnails");
            if (Directory.Exists(legacyThumbs) && !new DirectoryInfo(legacyThumbs).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var dstThumbs = Path.Combine(targetDir, "thumbnails");
                Directory.CreateDirectory(dstThumbs);
                foreach (var img in Directory.GetFiles(legacyThumbs, "img_*.png"))
                {
                    if (File.GetAttributes(img).HasFlag(FileAttributes.ReparsePoint)) continue;
                    var dstImg = Path.Combine(dstThumbs, Path.GetFileName(img));
                    if (!File.Exists(dstImg)) File.Copy(img, dstImg, overwrite: false);
                }
            }

            // 2. Use SQLite Backup API into a temp file, verify integrity, normalize thumbnail file names,
            //    and replace only if target DB does not exist OR is strictly ConfirmedEmpty (backed up first, B6).
            var legacyDb = Path.Combine(legacyDir, "history.db");
            var canReplaceTargetDb = !File.Exists(dstDb) || (isRetry && dstDbState == LegacyDbCheckState.ConfirmedEmpty);
            if (File.Exists(legacyDb) && canReplaceTargetDb)
            {
                CleanupTempSqliteFiles(tmpDb);

                var srcCs = new SqliteConnectionStringBuilder { DataSource = legacyDb, Mode = SqliteOpenMode.ReadOnly }.ToString();
                var tmpCs = new SqliteConnectionStringBuilder { DataSource = tmpDb, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
                using (var srcConn = new SqliteConnection(srcCs))
                using (var tmpConn = new SqliteConnection(tmpCs))
                {
                    srcConn.Open();
                    tmpConn.Open();
                    srcConn.BackupDatabase(tmpConn);

                    using (var chk = tmpConn.CreateCommand())
                    {
                        chk.CommandText = "PRAGMA quick_check;";
                        var result = chk.ExecuteScalar() as string;
                        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException($"Legacy database quick_check failed: {result}");
                    }

                    using var sel = tmpConn.CreateCommand();
                    sel.CommandText = "SELECT id, thumbnail_path FROM translations WHERE thumbnail_path IS NOT NULL;";
                    var updates = new List<(long Id, string FileName)>();
                    using (var r = sel.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            var raw = r.GetString(1);
                            var fileName = Path.GetFileName(raw);
                            if (!string.Equals(raw, fileName, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(fileName))
                            {
                                updates.Add((r.GetInt64(0), fileName));
                            }
                        }
                    }

                    foreach (var (id, fileName) in updates)
                    {
                        using var upd = tmpConn.CreateCommand();
                        upd.CommandText = "UPDATE translations SET thumbnail_path = $fn WHERE id = $id;";
                        upd.Parameters.AddWithValue("$fn", fileName);
                        upd.Parameters.AddWithValue("$id", id);
                        upd.ExecuteNonQuery();
                    }
                }
                SqliteConnection.ClearAllPools();

                // Safe backup-then-swap when replacing a confirmed-empty target DB (never destructive delete before move)
                var backupSuffix = $".empty-bak-{Guid.NewGuid():N}";
                var backedUpFiles = new List<(string Orig, string Backup)>();
                try
                {
                    foreach (var suffix in new[] { "", "-wal", "-shm" })
                    {
                        var orig = dstDb + suffix;
                        if (File.Exists(orig))
                        {
                            var bak = orig + backupSuffix;
                            File.Move(orig, bak, overwrite: false);
                            backedUpFiles.Add((orig, bak));
                        }
                    }

                    File.Move(tmpDb, dstDb, overwrite: false);

                    foreach (var (_, bak) in backedUpFiles)
                    {
                        try { if (File.Exists(bak)) File.Delete(bak); } catch { }
                    }
                }
                catch
                {
                    // Rollback backed-up files if move failed
                    foreach (var (orig, bak) in backedUpFiles)
                    {
                        try
                        {
                            if (!File.Exists(orig) && File.Exists(bak))
                                File.Move(bak, orig, overwrite: false);
                        }
                        catch { }
                    }
                    throw;
                }
            }

            // 3. Copy model cache & settings last, then write completion marker and remove in-progress flag
            foreach (var fileName in new[] { "model-cache.json", "settings.json" })
            {
                var src = Path.Combine(legacyDir, fileName);
                var dst = Path.Combine(targetDir, fileName);
                if (File.Exists(src) && !File.Exists(dst))
                    File.Copy(src, dst, overwrite: false);
            }

            File.WriteAllText(markerPath, DateTimeOffset.UtcNow.ToString("O"));
            if (File.Exists(inProgressPath)) File.Delete(inProgressPath);
        }
        catch
        {
            SqliteConnection.ClearAllPools();
            CleanupTempSqliteFiles(tmpDb);
        }
    }

    private static LegacyDbCheckState CheckHistoryDbState(string dbPath)
    {
        try
        {
            if (!File.Exists(dbPath)) return LegacyDbCheckState.ConfirmedEmpty;
            var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly }.ToString();
            using var conn = new SqliteConnection(cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM translations;";
            var count = Convert.ToInt64(cmd.ExecuteScalar());
            return count > 0 ? LegacyDbCheckState.ConfirmedNonEmpty : LegacyDbCheckState.ConfirmedEmpty;
        }
        catch
        {
            // Never assume empty on read error, lock, or corruption (B6)
            return LegacyDbCheckState.UnreadableOrUnknown;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private static void CleanupTempSqliteFiles(string basePath)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                var p = basePath + suffix;
                if (File.Exists(p)) File.Delete(p);
            }
            catch { }
        }
    }

    private static string ResolveWorkspaceRoot(string dataDirectory)
    {
        var trustedAgentDir = Path.Combine(dataDirectory, ".agents", "agents", "translator");
        Directory.CreateDirectory(trustedAgentDir);
        var agentMd = Path.Combine(trustedAgentDir, "agent.md");
        if (!File.Exists(agentMd))
        {
            File.WriteAllText(agentMd, """
                ---
                name: translator
                description: Minimal fast translator agent with no tools and stripped default system components.
                model: flash
                tools: []
                excludeDefaultComponents: true
                mainAgent: true
                ---

                You are a fast, accurate translator.
                Translate user-provided text or text inside images into natural, idiomatic Simplified Chinese (or English if the input is already Chinese).
                Output ONLY the translation. No explanations, no markdown wrappers, no greetings.
                """);
        }

        return dataDirectory;
    }
}
