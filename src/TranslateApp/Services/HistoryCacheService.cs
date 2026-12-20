using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgyTranslate.Models;
using Microsoft.Data.Sqlite;

namespace AgyTranslate.Services;

public sealed partial class HistoryCacheService : IDisposable
{
    private readonly string _connectionString;
    private readonly string _thumbnailsDir;
    private readonly object _lock = new();

    public HistoryCacheService(string databasePath, string thumbnailsDir)
    {
        _thumbnailsDir = thumbnailsDir;
        Directory.CreateDirectory(_thumbnailsDir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
    }

    private void InitializeSchema()
    {
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS translations (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    content_hash TEXT NOT NULL,
                    source_kind INTEGER NOT NULL,
                    source_text TEXT NOT NULL,
                    thumbnail_path TEXT,
                    target_language TEXT NOT NULL,
                    translated_text TEXT NOT NULL,
                    provider TEXT NOT NULL,
                    model_id TEXT NOT NULL,
                    effort TEXT NOT NULL,
                    hit_count INTEGER NOT NULL DEFAULT 1,
                    created_at INTEGER NOT NULL,
                    last_used_at INTEGER NOT NULL,
                    UNIQUE(content_hash, target_language)
                );
                CREATE INDEX IF NOT EXISTS idx_translations_last_used ON translations(last_used_at DESC);
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public static string ComputeTextHash(string rawText)
    {
        var normalized = NormalizeText(rawText);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("txt:" + normalized));
        return Convert.ToHexStringLower(bytes);
    }

    public static string ComputeImageHash(byte[] pngBytes)
    {
        var bytes = SHA256.HashData(pngBytes);
        return "img:" + Convert.ToHexStringLower(bytes);
    }

    public static string NormalizeText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var unified = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        return MultiSpaceRegex().Replace(unified, " ");
    }

    public HistoryEntry? TryGetFresh(string contentHash, string targetLanguage, int retentionDays)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToUnixTimeSeconds();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using var select = conn.CreateCommand();
            select.CommandText = """
                SELECT id, content_hash, source_kind, source_text, thumbnail_path, target_language,
                       translated_text, provider, model_id, effort, hit_count, created_at, last_used_at
                FROM translations
                WHERE content_hash = $hash AND target_language = $lang AND last_used_at >= $cutoff
                LIMIT 1;
                """;
            select.Parameters.AddWithValue("$hash", contentHash);
            select.Parameters.AddWithValue("$lang", targetLanguage);
            select.Parameters.AddWithValue("$cutoff", cutoff);

            using var reader = select.ExecuteReader();
            if (!reader.Read()) return null;

            var entry = ReadEntry(reader);
            reader.Close();

            using var update = conn.CreateCommand();
            update.CommandText = """
                UPDATE translations
                SET hit_count = hit_count + 1, last_used_at = $now
                WHERE id = $id;
                """;
            update.Parameters.AddWithValue("$now", now);
            update.Parameters.AddWithValue("$id", entry.Id);
            update.ExecuteNonQuery();

            entry.HitCount += 1;
            entry.LastUsedAt = DateTimeOffset.FromUnixTimeSeconds(now);
            return entry;
        }
    }

    public void Upsert(
        string contentHash,
        TranslationSourceKind sourceKind,
        string sourceText,
        byte[]? imagePngBytes,
        string targetLanguage,
        string translatedText,
        ProviderKind provider,
        string modelId,
        string effort)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string? thumbPath = null;
        if (sourceKind == TranslationSourceKind.Image && imagePngBytes is { Length: > 0 })
        {
            thumbPath = SaveThumbnail(contentHash, imagePngBytes);
        }

        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO translations (
                    content_hash, source_kind, source_text, thumbnail_path, target_language,
                    translated_text, provider, model_id, effort, hit_count, created_at, last_used_at
                )
                VALUES (
                    $hash, $kind, $src, $thumb, $lang,
                    $dst, $provider, $model, $effort, 1, $now, $now
                )
                ON CONFLICT(content_hash, target_language) DO UPDATE SET
                    translated_text = excluded.translated_text,
                    provider = excluded.provider,
                    model_id = excluded.model_id,
                    effort = excluded.effort,
                    thumbnail_path = COALESCE(excluded.thumbnail_path, translations.thumbnail_path),
                    hit_count = translations.hit_count + 1,
                    last_used_at = excluded.last_used_at;
                """;
            cmd.Parameters.AddWithValue("$hash", contentHash);
            cmd.Parameters.AddWithValue("$kind", (int)sourceKind);
            cmd.Parameters.AddWithValue("$src", sourceText);
            cmd.Parameters.AddWithValue("$thumb", (object?)thumbPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$lang", targetLanguage);
            cmd.Parameters.AddWithValue("$dst", translatedText);
            cmd.Parameters.AddWithValue("$provider", provider.ToString());
            cmd.Parameters.AddWithValue("$model", modelId);
            cmd.Parameters.AddWithValue("$effort", effort);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }
    }

    public List<HistoryEntry> QueryRecent(string? searchQuery = null, int limit = 80)
    {
        var list = new List<HistoryEntry>();
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(searchQuery))
            {
                cmd.CommandText = """
                    SELECT id, content_hash, source_kind, source_text, thumbnail_path, target_language,
                           translated_text, provider, model_id, effort, hit_count, created_at, last_used_at
                    FROM translations
                    ORDER BY last_used_at DESC
                    LIMIT $limit;
                    """;
            }
            else
            {
                cmd.CommandText = """
                    SELECT id, content_hash, source_kind, source_text, thumbnail_path, target_language,
                           translated_text, provider, model_id, effort, hit_count, created_at, last_used_at
                    FROM translations
                    WHERE source_text LIKE $q OR translated_text LIKE $q
                    ORDER BY last_used_at DESC
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$q", $"%{searchQuery.Trim()}%");
            }

            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadEntry(reader));
            }
        }
        return list;
    }

    private bool IsThumbnailsDirectorySafe()
    {
        try
        {
            if (!Directory.Exists(_thumbnailsDir)) return false;
            var dirInfo = new DirectoryInfo(_thumbnailsDir);
            if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string? ResolveSafeThumbnailPath(string? storedFileName)
    {
        if (string.IsNullOrWhiteSpace(storedFileName)) return null;
        var name = storedFileName.Trim();

        // Only allow strict generated SHA-256 PNG file names (no separators, drive letters, UNC, or '..')
        if (!SafeThumbFileNameRegex().IsMatch(name)) return null;

        try
        {
            if (!IsThumbnailsDirectorySafe())
                return null;

            var rootFull = Path.GetFullPath(_thumbnailsDir);
            if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
                rootFull += Path.DirectorySeparatorChar;

            var candidateFull = Path.GetFullPath(Path.Combine(rootFull, name));
            if (!candidateFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                return null;

            if (File.Exists(candidateFull))
            {
                var attrs = File.GetAttributes(candidateFull);
                if (attrs.HasFlag(FileAttributes.ReparsePoint))
                    return null;
            }

            return candidateFull;
        }
        catch
        {
            return null;
        }
    }

    public int PurgeExpired(int retentionDays)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToUnixTimeSeconds();
        var candidateThumbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stillReferenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int deleted;

        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT thumbnail_path FROM translations WHERE last_used_at < $cutoff AND thumbnail_path IS NOT NULL;";
                sel.Parameters.AddWithValue("$cutoff", cutoff);
                using var r = sel.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0)) candidateThumbs.Add(r.GetString(0));
                }
            }

            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM translations WHERE last_used_at < $cutoff;";
            del.Parameters.AddWithValue("$cutoff", cutoff);
            deleted = del.ExecuteNonQuery();

            if (candidateThumbs.Count > 0)
            {
                using var refCmd = conn.CreateCommand();
                refCmd.CommandText = "SELECT DISTINCT thumbnail_path FROM translations WHERE thumbnail_path IS NOT NULL;";
                using var rr = refCmd.ExecuteReader();
                while (rr.Read())
                {
                    if (!rr.IsDBNull(0)) stillReferenced.Add(rr.GetString(0));
                }
            }
        }

        foreach (var fileName in candidateThumbs)
        {
            if (stillReferenced.Contains(fileName)) continue;
            var safePath = ResolveSafeThumbnailPath(fileName);
            if (safePath != null) TryDeleteFile(safePath);
        }

        return deleted;
    }

    public void DeleteEntry(long id)
    {
        string? thumb = null;
        bool hasOtherRefs = false;
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT thumbnail_path FROM translations WHERE id = $id;";
                sel.Parameters.AddWithValue("$id", id);
                thumb = sel.ExecuteScalar() as string;
            }

            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM translations WHERE id = $id;";
            del.Parameters.AddWithValue("$id", id);
            del.ExecuteNonQuery();

            if (!string.IsNullOrWhiteSpace(thumb))
            {
                using var refCheck = conn.CreateCommand();
                refCheck.CommandText = "SELECT COUNT(*) FROM translations WHERE thumbnail_path = $thumb;";
                refCheck.Parameters.AddWithValue("$thumb", thumb);
                hasOtherRefs = Convert.ToInt32(refCheck.ExecuteScalar()) > 0;
            }
        }

        if (!string.IsNullOrWhiteSpace(thumb) && !hasOtherRefs)
        {
            var safePath = ResolveSafeThumbnailPath(thumb);
            if (safePath != null) TryDeleteFile(safePath);
        }
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM translations; VACUUM;";
            cmd.ExecuteNonQuery();
        }

        try
        {
            if (!IsThumbnailsDirectorySafe()) return;
            foreach (var file in Directory.GetFiles(_thumbnailsDir, "img_*.png"))
            {
                var safePath = ResolveSafeThumbnailPath(Path.GetFileName(file));
                if (safePath != null) TryDeleteFile(safePath);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    public int GetTotalCount()
    {
        lock (_lock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM translations;";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    private string? SaveThumbnail(string contentHash, byte[] pngBytes)
    {
        try
        {
            var safeName = contentHash.Replace(":", "_") + ".png";
            var fullPath = ResolveSafeThumbnailPath(safeName);
            if (fullPath == null) return null;
            if (File.Exists(fullPath)) return safeName;

            using var ms = new MemoryStream(pngBytes);
            using var original = Image.FromStream(ms);
            const int maxSide = 420;
            var scale = Math.Min(1.0, Math.Min((double)maxSide / original.Width, (double)maxSide / original.Height));
            var w = Math.Max(1, (int)Math.Round(original.Width * scale));
            var h = Math.Max(1, (int)Math.Round(original.Height * scale));

            using var resized = new Bitmap(w, h);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(original, 0, 0, w, h);
            }

            resized.Save(fullPath, ImageFormat.Png);
            return safeName;
        }
        catch
        {
            return null;
        }
    }

    private static HistoryEntry ReadEntry(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ContentHash = r.GetString(1),
        SourceKind = (TranslationSourceKind)r.GetInt32(2),
        SourceText = r.GetString(3),
        ThumbnailPath = r.IsDBNull(4) ? null : r.GetString(4),
        TargetLanguage = r.GetString(5),
        TranslatedText = r.GetString(6),
        Provider = r.GetString(7),
        ModelId = r.GetString(8),
        Effort = r.GetString(9),
        HitCount = r.GetInt32(10),
        CreatedAt = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(11)),
        LastUsedAt = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(12))
    };

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore locked files
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
    }

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\Aimg_[0-9a-f]{64}\.png\z", RegexOptions.Compiled)]
    private static partial Regex SafeThumbFileNameRegex();
}
