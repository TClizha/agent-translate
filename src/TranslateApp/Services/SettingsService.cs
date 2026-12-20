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
    public string SettingsPath { get; }
    public string ModelCachePath { get; }
    public string DatabasePath { get; }
    public string ThumbnailsDirectory { get; }
    public string WorkspaceRoot { get; }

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

        SettingsPath = Path.Combine(DataDirectory, "settings.json");
        ModelCachePath = Path.Combine(DataDirectory, "model-cache.json");
        DatabasePath = Path.Combine(DataDirectory, "history.db");
        ThumbnailsDirectory = Path.Combine(DataDirectory, "thumbnails");
        Directory.CreateDirectory(ThumbnailsDirectory);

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
                    NormalizeDefaults(loaded);
                    loaded.InitializeRuntimeFromDefaults();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config
        }

        var fresh = new AppSettings();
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

    public ModelCatalog? LoadCachedCatalog(ProviderKind provider)
    {
        try
        {
            if (!File.Exists(ModelCachePath)) return null;
            var json = File.ReadAllText(ModelCachePath);
            var map = JsonSerializer.Deserialize<Dictionary<string, ModelCatalog>>(json, JsonOptions);
            if (map != null && map.TryGetValue(provider.ToString(), out var catalog) && catalog.Models.Count > 0)
                return catalog;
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
            Dictionary<string, ModelCatalog> map;
            if (File.Exists(ModelCachePath))
            {
                var existing = File.ReadAllText(ModelCachePath);
                map = JsonSerializer.Deserialize<Dictionary<string, ModelCatalog>>(existing, JsonOptions)
                    ?? new Dictionary<string, ModelCatalog>();
            }
            else
            {
                map = new Dictionary<string, ModelCatalog>();
            }

            map[catalog.Provider.ToString()] = catalog;
            File.WriteAllText(ModelCachePath, JsonSerializer.Serialize(map, JsonOptions));
        }
        catch
        {
            // Best-effort cache write
        }
    }

    public string? ResolveAgyBinary()
    {
        if (!string.IsNullOrWhiteSpace(Current.AntigravityBinaryPath) && File.Exists(Current.AntigravityBinaryPath))
            return Current.AntigravityBinaryPath;

        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "agy.exe"),
            FindOnPath("agy.exe"),
            FindOnPath("agy.cmd"),
        };

        return candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
    }

    public string? ResolveCodexBinary()
    {
        if (!string.IsNullOrWhiteSpace(Current.CodexBinaryPath) && File.Exists(Current.CodexBinaryPath))
            return Current.CodexBinaryPath;

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            FindOnPath("codex.exe"),
            FindOnPath("codex.cmd"),
            Path.Combine(appData, "npm", "codex.cmd"),
            Path.Combine(localAppData, "Programs", "codex", "codex.exe"),
        };

        return candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
    }

    private static void NormalizeDefaults(AppSettings s)
    {
        if (s.CacheRetentionDays < 1) s.CacheRetentionDays = 30;
        if (s.MaxTurnsPerSession < 2) s.MaxTurnsPerSession = 10;
        if (s.SessionIdleResetMinutes < 1) s.SessionIdleResetMinutes = 5;
        if (s.InactiveEngineIdleDisposeMinutes < 2) s.InactiveEngineIdleDisposeMinutes = 15;
        if (string.IsNullOrWhiteSpace(s.TargetLanguage)) s.TargetLanguage = "Simplified Chinese";
        if (string.IsNullOrWhiteSpace(s.TextHotkey)) s.TextHotkey = "Alt+Q";
        if (string.IsNullOrWhiteSpace(s.ScreenshotHotkey)) s.ScreenshotHotkey = "Alt+W";
        if (string.IsNullOrWhiteSpace(s.AntigravityAgentName)) s.AntigravityAgentName = "translator";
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

            // If this is a clean, already-populated AgentTranslate directory (and not recovering from an interrupted migration), skip.
            if (!isRetry && File.Exists(dstSettings) && File.Exists(dstDb))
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

            // 2. Use SQLite Backup API into a temp file, verify integrity, normalize thumbnail file names, then move atomically
            var legacyDb = Path.Combine(legacyDir, "history.db");
            if (File.Exists(legacyDb) && !File.Exists(dstDb))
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
                File.Move(tmpDb, dstDb, overwrite: false);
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
            // Clean up any partial temporary database so next startup can safely retry
            SqliteConnection.ClearAllPools();
            CleanupTempSqliteFiles(tmpDb);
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
            catch
            {
                // Ignore temp cleanup failure
            }
        }
    }

    private static string ResolveWorkspaceRoot(string dataDirectory)
    {
        // Always use a trusted workspace inside DataDirectory so untrusted parent folders cannot hijack agent.md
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

    private static string? FindOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(full)) return full;
            }
            catch
            {
                // Ignore malformed PATH segments
            }
        }
        return null;
    }
}
