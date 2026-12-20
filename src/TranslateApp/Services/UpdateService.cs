using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgyTranslate.Services;

public sealed record ReleaseUpdateInfo(
    string Version,
    string TagName,
    string ReleaseUrl,
    string ReleaseNotes,
    string AssetName,
    string AssetDownloadUrl,
    string ChecksumsDownloadUrl,
    bool IsPortableAsset);

/// <summary>
/// Checks official GitHub Releases for newer AgentTranslate versions using manual per-hop
/// HTTPS redirect validation, verifies downloaded installers/portable archives against
/// <c>SHA256SUMS.txt</c>, and performs safe user-confirmed upgrades with rollback support.
/// </summary>
public sealed partial class UpdateService
{
    private const string RepoOwner = "TClizha";
    private const string RepoName = "agent-translate";
    private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private const int MaxRedirectHops = 5;
    private const long MaxMetadataBytes = 2 * 1024 * 1024;   // 2 MB
    private const long MaxChecksumsBytes = 64 * 1024;        // 64 KB
    private const long MaxPackageBytes = 250 * 1024 * 1024;  // 250 MB
    private const int MaxZipEntries = 50;
    private const long MaxZipEntryBytes = 150 * 1024 * 1024; // 150 MB
    private const long MaxZipTotalBytes = 200 * 1024 * 1024; // 200 MB

    private static readonly HashSet<string> AllowedApiHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com"
    };

    private static readonly HashSet<string> AllowedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    private static readonly HashSet<string> AllowedPortableTopLevelFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "AgentTranslate.exe",
        "LICENSE",
        "THIRD-PARTY-NOTICES.txt",
        "README.md",
        "portable.flag"
    };

    // Disable AllowAutoRedirect on ALL HTTP clients so every redirect hop is validated BEFORE connecting (B2)
    private static readonly HttpClient Http = CreateNoRedirectClient(TimeSpan.FromSeconds(25));
    private readonly SemaphoreSlim _updateLock = new(1, 1);

    private static HttpClient CreateNoRedirectClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"AgentTranslate/{GetCurrentVersion()}");
        return client;
    }

    public static string GetCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        }

        var v = asm.GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.2.0";
    }

    public static bool IsNewerVersion(string candidateVersion, string currentVersion)
    {
        if (!TryParseSemVer(candidateVersion, out var candCore, out var candPre)) return false;
        if (!TryParseSemVer(currentVersion, out var curCore, out var curPre)) return false;

        var cmp = candCore.CompareTo(curCore);
        if (cmp != 0) return cmp > 0;

        if (string.IsNullOrEmpty(candPre) && !string.IsNullOrEmpty(curPre)) return true;
        if (!string.IsNullOrEmpty(candPre) && string.IsNullOrEmpty(curPre)) return false;
        return string.Compare(candPre, curPre, StringComparison.OrdinalIgnoreCase) > 0;
    }

    public static bool TryParseSemVer(string raw, out Version core, out string preRelease)
    {
        core = new Version(0, 0, 0);
        preRelease = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim().TrimStart('v', 'V');
        var plusIdx = trimmed.IndexOf('+');
        if (plusIdx >= 0) trimmed = trimmed[..plusIdx];

        var dashIdx = trimmed.IndexOf('-');
        string corePart;
        if (dashIdx >= 0)
        {
            corePart = trimmed[..dashIdx];
            preRelease = trimmed[(dashIdx + 1)..];
        }
        else
        {
            corePart = trimmed;
        }

        var parts = corePart.Split('.');
        if (parts.Length < 2 || parts.Length > 3) return false;
        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor)) return false;
        var patch = 0;
        if (parts.Length == 3 && !int.TryParse(parts[2], out patch)) return false;

        core = new Version(major, minor, patch);
        return true;
    }

    public static bool IsTrustedHttpsUri(Uri? uri, IReadOnlySet<string> allowedHosts)
    {
        if (uri == null || !uri.IsAbsoluteUri) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        return allowedHosts.Contains(uri.Host);
    }

    public static bool IsTrustedDownloadUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsTrustedHttpsUri(uri, AllowedDownloadHosts);

    public static bool IsTrustedInitialAssetUrl(string? url, string tagName, string expectedAssetName)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!IsTrustedHttpsUri(uri, AllowedDownloadHosts)) return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)) return false;

        var expectedPath = $"/{RepoOwner}/{RepoName}/releases/download/{Uri.EscapeDataString(tagName)}/{Uri.EscapeDataString(expectedAssetName)}";
        return string.Equals(uri.AbsolutePath, expectedPath, StringComparison.Ordinal);
    }

    public static Dictionary<string, string> ParseSha256Sums(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(content)) return map;

        foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Sha256LineRegex().Match(rawLine.Trim());
            if (m.Success)
            {
                map[m.Groups[2].Value.Trim()] = m.Groups[1].Value.ToLowerInvariant();
            }
        }
        return map;
    }

    public async Task<ReleaseUpdateInfo?> CheckForUpdateAsync(bool isPortableMode, CancellationToken ct = default)
    {
        using var resp = await SendTrustedGetAsync(
            Http,
            LatestReleaseApiUrl,
            uri => IsTrustedHttpsUri(uri, AllowedApiHosts),
            uri => IsTrustedHttpsUri(uri, AllowedApiHosts),
            acceptHeader: "application/vnd.github+json",
            ct).ConfigureAwait(false);

        var json = await ReadBoundedStringAsync(resp, MaxMetadataBytes, ct).ConfigureAwait(false);
        var root = JsonNode.Parse(json) as JsonObject;
        if (root == null) return null;

        var tagName = root["tag_name"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(tagName)) return null;

        var latestVersion = tagName.TrimStart('v', 'V');
        if (!IsNewerVersion(latestVersion, GetCurrentVersion()))
            return null;

        var releaseUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/tag/{Uri.EscapeDataString(tagName)}";
        var notes = root["body"]?.GetValue<string>() ?? string.Empty;

        var expectedAssetName = isPortableMode
            ? $"AgentTranslate-v{latestVersion}-win-x64-portable.zip"
            : $"AgentTranslate-v{latestVersion}-win-x64-setup.exe";

        string? assetUrl = null;
        string? checksumsUrl = null;

        if (root["assets"] is JsonArray assets)
        {
            foreach (var asset in assets)
            {
                var name = asset?["name"]?.GetValue<string>();
                var dl = asset?["browser_download_url"]?.GetValue<string>();
                if (string.Equals(name, expectedAssetName, StringComparison.OrdinalIgnoreCase))
                    assetUrl = dl;
                else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    checksumsUrl = dl;
            }
        }

        if (!IsTrustedInitialAssetUrl(assetUrl, tagName, expectedAssetName) ||
            !IsTrustedInitialAssetUrl(checksumsUrl, tagName, "SHA256SUMS.txt"))
        {
            return null;
        }

        return new ReleaseUpdateInfo(
            Version: latestVersion,
            TagName: tagName,
            ReleaseUrl: releaseUrl,
            ReleaseNotes: notes,
            AssetName: expectedAssetName,
            AssetDownloadUrl: assetUrl!,
            ChecksumsDownloadUrl: checksumsUrl!,
            IsPortableAsset: isPortableMode);
    }

    public async Task<string> DownloadAndVerifyAsync(
        ReleaseUpdateInfo update,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        if (!await _updateLock.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("已有更新任务正在进行中，请稍候。");

        string? uniqueUpdateDir = null;
        try
        {
            if (!IsTrustedInitialAssetUrl(update.AssetDownloadUrl, update.TagName, update.AssetName) ||
                !IsTrustedInitialAssetUrl(update.ChecksumsDownloadUrl, update.TagName, "SHA256SUMS.txt"))
            {
                throw new InvalidOperationException("更新下载地址未绑定到受信任的官方 GitHub Release 仓库与标签。");
            }

            // 1. Download & parse SHA256SUMS.txt with manual per-hop redirect validation
            statusProgress?.Report("正在获取 SHA256SUMS.txt 校验清单...");
            string sumsText;
            using (var sumsResp = await SendTrustedGetAsync(
                Http,
                update.ChecksumsDownloadUrl,
                uri => IsTrustedInitialAssetUrl(uri.ToString(), update.TagName, "SHA256SUMS.txt"),
                uri => IsTrustedHttpsUri(uri, AllowedDownloadHosts),
                acceptHeader: null,
                ct).ConfigureAwait(false))
            {
                sumsText = await ReadBoundedStringAsync(sumsResp, MaxChecksumsBytes, ct).ConfigureAwait(false);
            }

            var sums = ParseSha256Sums(sumsText);
            if (!sums.TryGetValue(update.AssetName, out var expectedHash))
                throw new InvalidOperationException($"SHA256SUMS.txt 中未找到目标文件 {update.AssetName} 的哈希校验值，已中止更新。");

            // 2. Create unique non-predictable staging directory per update attempt (B3)
            var safeVersionDir = SafePathSegmentRegex().Replace(update.Version, "_");
            uniqueUpdateDir = Path.Combine(
                Path.GetTempPath(),
                "AgentTranslate",
                "updates",
                $"{safeVersionDir}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(uniqueUpdateDir);
            EnsureDirectoryIsNotReparsePoint(uniqueUpdateDir);

            var targetPath = Path.Combine(uniqueUpdateDir, update.AssetName);
            var tmpDownloadPath = targetPath + ".downloading";

            // 3. Download package with full-stream timeout + size cap + per-hop redirect validation (B2 + W6)
            statusProgress?.Report($"正在下载 {update.AssetName}...");
            using var fullDownloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fullDownloadCts.CancelAfter(TimeSpan.FromMinutes(5));

            using (var dlClient = CreateNoRedirectClient(Timeout.InfiniteTimeSpan))
            using (var resp = await SendTrustedGetAsync(
                dlClient,
                update.AssetDownloadUrl,
                uri => IsTrustedInitialAssetUrl(uri.ToString(), update.TagName, update.AssetName),
                uri => IsTrustedHttpsUri(uri, AllowedDownloadHosts),
                acceptHeader: null,
                fullDownloadCts.Token).ConfigureAwait(false))
            {
                await CopyBoundedToFileAsync(resp, tmpDownloadPath, MaxPackageBytes, fullDownloadCts.Token).ConfigureAwait(false);
            }

            // 4. Verify SHA-256 before moving into place
            statusProgress?.Report("正在校验文件 SHA-256 完整性...");
            string actualHash;
            await using (var verifyStream = File.OpenRead(tmpDownloadPath))
            {
                var hashBytes = await SHA256.HashDataAsync(verifyStream, ct).ConfigureAwait(false);
                actualHash = Convert.ToHexStringLower(hashBytes);
            }

            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"SHA-256 校验失败！预期 {expectedHash[..12]}...，实际 {actualHash[..12]}...，已删除损坏文件。");
            }

            File.Move(tmpDownloadPath, targetPath, overwrite: false);
            var completedPath = targetPath;
            uniqueUpdateDir = null; // hand ownership to caller
            return completedPath;
        }
        finally
        {
            if (uniqueUpdateDir != null)
            {
                try { Directory.Delete(uniqueUpdateDir, recursive: true); } catch { }
            }
            _updateLock.Release();
        }
    }

    public void LaunchVerifiedUpgrade(ReleaseUpdateInfo update, string verifiedPackagePath)
    {
        if (!File.Exists(verifiedPackagePath))
            throw new FileNotFoundException("已校验的更新包不存在。", verifiedPackagePath);

        if (!update.IsPortableAsset)
        {
            // User-level Inno Setup installer (PrivilegesRequired=lowest, no UAC)
            Process.Start(new ProcessStartInfo
            {
                FileName = verifiedPackagePath,
                Arguments = "/CLOSEAPPLICATIONS",
                UseShellExecute = true
            });
            return;
        }

        // Portable mode: safely extract into sibling unique stage dir, verify no reparse points,
        // and run a -LiteralPath PowerShell script with backup & rollback via trusted System32 PowerShell (B3).
        var updateRunDir = Path.GetDirectoryName(verifiedPackagePath)!;
        EnsureDirectoryIsNotReparsePoint(updateRunDir);

        var stageDir = Path.Combine(updateRunDir, $"stage_{Guid.NewGuid():N}");
        ExtractZipSafely(verifiedPackagePath, stageDir);

        var stagedExe = Path.Combine(stageDir, "AgentTranslate.exe");
        if (!File.Exists(stagedExe))
            throw new InvalidOperationException("便携版更新压缩包中缺少 AgentTranslate.exe。");

        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        EnsureDirectoryIsNotReparsePoint(appDir);

        var dstLicenses = Path.Combine(appDir, "licenses");
        if (Directory.Exists(dstLicenses))
            EnsureDirectoryIsNotReparsePoint(dstLicenses);

        var systemPowerShell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        if (!File.Exists(systemPowerShell))
            throw new FileNotFoundException($"未找到系统 PowerShell：{systemPowerShell}");

        var pid = Environment.ProcessId;
        var scriptPath = Path.Combine(updateRunDir, $"apply-portable-update-{Guid.NewGuid():N}.ps1");

        File.WriteAllText(scriptPath, """
            param([int]$TargetPid, [string]$StageDir, [string]$AppDir)
            $ErrorActionPreference = 'Stop'

            function Assert-NoReparsePoint([string]$p) {
                if (Test-Path -LiteralPath $p) {
                    $item = Get-Item -LiteralPath $p -Force
                    if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                        throw "Blocked unsafe reparse point: $p"
                    }
                }
            }

            try {
                # 1. Confirm host process has genuinely exited before mutating binaries
                $exited = $false
                for ($i = 0; $i -lt 60; $i++) {
                    if (-not (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue)) {
                        $exited = $true
                        break
                    }
                    Start-Sleep -Milliseconds 500
                }
                if (-not $exited) {
                    throw "AgentTranslate process ($TargetPid) did not exit within 30 seconds."
                }

                Assert-NoReparsePoint $AppDir
                Assert-NoReparsePoint $StageDir

                # Use exclusive per-run random names for all staging & backup paths so we NEVER delete pre-existing user files (B3-R1)
                $runId = [Guid]::NewGuid().ToString('N')
                $exeTarget = Join-Path $AppDir 'AgentTranslate.exe'
                $exeNew = Join-Path $AppDir "AgentTranslate.exe.new.$runId"
                $exeBak = Join-Path $AppDir "AgentTranslate.exe.bak.$runId"
                $licTarget = Join-Path $AppDir 'licenses'
                $licNew = Join-Path $AppDir "licenses.new.$runId"
                $licBak = Join-Path $AppDir "licenses.bak.$runId"

                Assert-NoReparsePoint $exeTarget
                Assert-NoReparsePoint $licTarget

                $exeBackedUp = $false
                $exeInstalled = $false
                $licBackedUp = $false
                $licInstalled = $false
                $docRecords = @()

                try {
                    # Stage same-volume replacements first
                    Copy-Item -LiteralPath (Join-Path $StageDir 'AgentTranslate.exe') -Destination $exeNew -Force

                    $srcLic = Join-Path $StageDir 'licenses'
                    if (Test-Path -LiteralPath $srcLic) {
                        Copy-Item -LiteralPath $srcLic -Destination $licNew -Recurse -Force
                    }

                    # Swap executable: record backup IMMEDIATELY after moving original so mid-swap failure still rolls back (B3-R2)
                    if (Test-Path -LiteralPath $exeTarget) {
                        Move-Item -LiteralPath $exeTarget -Destination $exeBak -Force
                        $exeBackedUp = $true
                    }
                    Move-Item -LiteralPath $exeNew -Destination $exeTarget -Force
                    $exeInstalled = $true

                    # Swap licenses directory: record backup IMMEDIATELY after moving original (B3-R2)
                    if (Test-Path -LiteralPath $licNew) {
                        if (Test-Path -LiteralPath $licTarget) {
                            Move-Item -LiteralPath $licTarget -Destination $licBak -Force
                            $licBackedUp = $true
                        }
                        Move-Item -LiteralPath $licNew -Destination $licTarget -Force
                        $licInstalled = $true
                    }

                    # Swap whitelisted root docs: register rollback record IMMEDIATELY when original is moved (B3-R2)
                    foreach ($name in @('LICENSE', 'THIRD-PARTY-NOTICES.txt', 'README.md')) {
                        $src = Join-Path $StageDir $name
                        if (Test-Path -LiteralPath $src) {
                            $dst = Join-Path $AppDir $name
                            Assert-NoReparsePoint $dst
                            $docNew = Join-Path $AppDir "$name.new.$runId"
                            $docBak = Join-Path $AppDir "$name.bak.$runId"
                            Copy-Item -LiteralPath $src -Destination $docNew -Force
                            $rec = [PSCustomObject]@{ Dst = $dst; New = $docNew; Bak = $docBak; BackedUp = $false; Installed = $false }
                            $docRecords += $rec
                            if (Test-Path -LiteralPath $dst) {
                                Move-Item -LiteralPath $dst -Destination $docBak -Force
                                $rec.BackedUp = $true
                            }
                            Move-Item -LiteralPath $docNew -Destination $dst -Force
                            $rec.Installed = $true
                        }
                    }

                    # Launch updated binary INSIDE rollback scope and treat ANY premature exit within 600ms as failure (B3-R2)
                    $startedProc = Start-Process -FilePath $exeTarget -WorkingDirectory $AppDir -PassThru
                    if ($null -eq $startedProc) {
                        throw "Failed to start updated AgentTranslate.exe."
                    }
                    Start-Sleep -Milliseconds 600
                    if ($startedProc.HasExited) {
                        throw "Updated AgentTranslate.exe exited prematurely (code $($startedProc.ExitCode))."
                    }

                    # Confirmed running: clean up ONLY this run's exclusive backups
                    if ($exeBackedUp -and (Test-Path -LiteralPath $exeBak)) { Remove-Item -LiteralPath $exeBak -Force -ErrorAction SilentlyContinue }
                    if ($licBackedUp -and (Test-Path -LiteralPath $licBak)) { Remove-Item -LiteralPath $licBak -Recurse -Force -ErrorAction SilentlyContinue }
                    foreach ($d in $docRecords) {
                        if ($d.BackedUp -and (Test-Path -LiteralPath $d.Bak)) {
                            Remove-Item -LiteralPath $d.Bak -Force -ErrorAction SilentlyContinue
                        }
                    }
                } catch {
                    $origErr = $_.Exception.Message
                    $rollbackErrors = @()

                    # Clean up staged .new files belonging to this run
                    if (Test-Path -LiteralPath $exeNew) { Remove-Item -LiteralPath $exeNew -Force -ErrorAction SilentlyContinue }
                    if (Test-Path -LiteralPath $licNew) { Remove-Item -LiteralPath $licNew -Recurse -Force -ErrorAction SilentlyContinue }

                    # Roll back docs (handles both mid-swap and post-swap failures, and verifies target restored)
                    foreach ($d in $docRecords) {
                        try {
                            if (Test-Path -LiteralPath $d.New) { Remove-Item -LiteralPath $d.New -Force -ErrorAction SilentlyContinue }
                            if ($d.Installed -and (Test-Path -LiteralPath $d.Dst)) { Remove-Item -LiteralPath $d.Dst -Force }
                            if ($d.BackedUp) {
                                if (Test-Path -LiteralPath $d.Bak) {
                                    Move-Item -LiteralPath $d.Bak -Destination $d.Dst -Force
                                }
                                if (-not (Test-Path -LiteralPath $d.Dst)) {
                                    $rollbackErrors += "Doc $($d.Dst): failed to verify restoration"
                                }
                            }
                        } catch {
                            $rollbackErrors += "Doc $($d.Dst): $($_.Exception.Message)"
                        }
                    }

                    # Roll back licenses (handles mid-swap backup-only state too)
                    if ($licBackedUp -or $licInstalled) {
                        try {
                            if ($licInstalled -and (Test-Path -LiteralPath $licTarget)) { Remove-Item -LiteralPath $licTarget -Recurse -Force }
                            if ($licBackedUp) {
                                if (Test-Path -LiteralPath $licBak) {
                                    Move-Item -LiteralPath $licBak -Destination $licTarget -Force
                                }
                                if (-not (Test-Path -LiteralPath $licTarget)) {
                                    $rollbackErrors += "licenses: failed to verify restoration"
                                }
                            }
                        } catch {
                            $rollbackErrors += "licenses: $($_.Exception.Message)"
                        }
                    }

                    # Roll back executable (handles mid-swap backup-only state too)
                    if ($exeBackedUp -or $exeInstalled) {
                        try {
                            if ($exeInstalled -and (Test-Path -LiteralPath $exeTarget)) { Remove-Item -LiteralPath $exeTarget -Force }
                            if ($exeBackedUp) {
                                if (Test-Path -LiteralPath $exeBak) {
                                    Move-Item -LiteralPath $exeBak -Destination $exeTarget -Force
                                }
                                if (-not (Test-Path -LiteralPath $exeTarget)) {
                                    $rollbackErrors += "AgentTranslate.exe: failed to verify restoration"
                                }
                            }
                        } catch {
                            $rollbackErrors += "AgentTranslate.exe: $($_.Exception.Message)"
                        }
                    }

                    if ($rollbackErrors.Count -eq 0) {
                        throw "升级失败并已完整回滚至旧版本：`n$origErr"
                    } else {
                        $rbText = ($rollbackErrors -join "`n")
                        throw "升级失败且回滚未完全成功（备份文件已保留在目录中以防数据丢失）：`n原因：$origErr`n回滚异常：$rbText"
                    }
                }
            } catch {
                try {
                    Add-Type -AssemblyName PresentationFramework -ErrorAction SilentlyContinue
                    [System.Windows.MessageBox]::Show($_.Exception.Message, "AgentTranslate 升级失败") | Out-Null
                } catch {}
            }
            """, new UTF8Encoding(false));

        var psi = new ProcessStartInfo
        {
            FileName = systemPowerShell,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("-TargetPid");
        psi.ArgumentList.Add(pid.ToString());
        psi.ArgumentList.Add("-StageDir");
        psi.ArgumentList.Add(stageDir);
        psi.ArgumentList.Add("-AppDir");
        psi.ArgumentList.Add(appDir);

        Process.Start(psi);
    }

    public static async Task<HttpResponseMessage> SendTrustedGetAsync(
        HttpClient client,
        string initialUrl,
        Func<Uri, bool> initialValidator,
        Func<Uri, bool> redirectValidator,
        string? acceptHeader,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(initialUrl, UriKind.Absolute, out var currentUri) || !initialValidator(currentUri))
            throw new InvalidOperationException($"初始请求 URL 未通过白名单安全校验：{initialUrl}");

        for (int hop = 0; hop <= MaxRedirectHops; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            if (!string.IsNullOrEmpty(acceptHeader))
                req.Headers.Accept.ParseAdd(acceptHeader);

            var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirectStatus(resp.StatusCode))
            {
                var location = resp.Headers.Location;
                resp.Dispose();
                if (location == null)
                    throw new InvalidOperationException("服务端返回了缺少 Location 头的重定向响应。");

                var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (!redirectValidator(nextUri))
                    throw new InvalidOperationException($"已拦截不受信任的重定向目标：{nextUri.Scheme}://{nextUri.Host}:{nextUri.Port}");

                currentUri = nextUri;
                continue;
            }

            if (!resp.IsSuccessStatusCode)
            {
                var code = (int)resp.StatusCode;
                resp.Dispose();
                throw new HttpRequestException($"HTTP 请求失败（状态码 {code}）。");
            }

            return resp;
        }

        throw new InvalidOperationException($"更新请求重定向次数超过上限（{MaxRedirectHops} 次）。");
    }

    private static bool IsRedirectStatus(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    private static async Task<string> ReadBoundedStringAsync(HttpResponseMessage resp, long maxBytes, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes)
            throw new InvalidOperationException($"响应体大小 ({cl} B) 超过安全上限 ({maxBytes} B)。");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException($"响应体实际大小超过安全上限 ({maxBytes} B)。");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task CopyBoundedToFileAsync(HttpResponseMessage resp, string dstPath, long maxBytes, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes)
            throw new InvalidOperationException($"下载包大小 ({cl} B) 超过安全上限 ({maxBytes} B)。");

        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(dstPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException($"下载包实际大小超过安全上限 ({maxBytes} B)。");
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    public static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        EnsureDirectoryIsNotReparsePoint(destinationDir);

        var destRoot = Path.GetFullPath(destinationDir);
        if (!destRoot.EndsWith(Path.DirectorySeparatorChar))
            destRoot += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxZipEntries)
            throw new InvalidOperationException($"便携更新包条目数过多（{archive.Entries.Count} > {MaxZipEntries}），已拒绝解压。");

        long totalUncompressed = 0;
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue; // directory marker

            var normalizedEntry = entry.FullName.Replace('\\', '/');
            if (normalizedEntry.StartsWith('/') || normalizedEntry.Contains(':') || normalizedEntry.Contains(".."))
                throw new InvalidOperationException($"便携更新包包含非法条目路径：{entry.FullName}");

            var isAllowed = AllowedPortableTopLevelFiles.Contains(normalizedEntry)
                || (normalizedEntry.StartsWith("licenses/", StringComparison.OrdinalIgnoreCase) &&
                    !normalizedEntry["licenses/".Length..].Contains('/'));
            if (!isAllowed)
                throw new InvalidOperationException($"便携更新包包含未在白名单内的文件：{entry.FullName}");

            var targetPath = Path.GetFullPath(Path.Combine(destRoot, normalizedEntry.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"压缩包包含非法越界路径：{entry.FullName}");

            if (!seenTargets.Add(targetPath))
                throw new InvalidOperationException($"压缩包包含重复目标路径：{entry.FullName}");

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
                EnsureDirectoryIsNotReparsePoint(parent);
            }

            // Stream with strict per-entry and total byte caps (guards against ZIP bombs even with forged header Length)
            using var entryStream = entry.Open();
            using var outStream = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920);
            var buf = new byte[81920];
            long entryBytes = 0;
            int n;
            while ((n = entryStream.Read(buf, 0, buf.Length)) > 0)
            {
                entryBytes += n;
                totalUncompressed += n;
                if (entryBytes > MaxZipEntryBytes || totalUncompressed > MaxZipTotalBytes)
                    throw new InvalidOperationException("便携更新包解压体积超过安全上限，已中止解压。");
                outStream.Write(buf, 0, n);
            }
        }
    }

    private static void EnsureDirectoryIsNotReparsePoint(string path)
    {
        if (!Directory.Exists(path)) return;
        var info = new DirectoryInfo(path);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"检测到不安全的符号链接/重解析点目录：{path}");
    }

    [GeneratedRegex(@"^([0-9a-fA-F]{64})\s+\*?(.+)$", RegexOptions.Compiled)]
    private static partial Regex Sha256LineRegex();

    [GeneratedRegex(@"[^0-9A-Za-z._-]", RegexOptions.Compiled)]
    private static partial Regex SafePathSegmentRegex();
}
