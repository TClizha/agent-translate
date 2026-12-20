using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgyTranslate.Models;

namespace AgyTranslate.Services;

/// <summary>
/// Loads built-in and user-declared JSON/JSONC provider presets (<c>data/providers/*.json</c>),
/// enforces built-in ID reservation, interpreter/UNC guardrails, trust fingerprints,
/// argument validation, and instantiates protocol engines.
/// </summary>
public sealed partial class ProviderRegistry
{
    public static readonly IReadOnlySet<string> SupportedDrivers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "acp",
        "codex-app-server",
        "claude-stream-json",
        "pi-rpc"
    };

    public static readonly IReadOnlySet<string> ReservedBuiltInIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "antigravity",
        "codex",
        "claude-code",
        "pi"
    };

    // Generic OS shells, script hosts, and living-off-the-land binaries forbidden in custom presets
    private static readonly HashSet<string> DisallowedCustomInterpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "cmd.exe",
        "powershell", "powershell.exe",
        "pwsh", "pwsh.exe",
        "wscript", "wscript.exe",
        "cscript", "cscript.exe",
        "mshta", "mshta.exe",
        "rundll32", "rundll32.exe",
        "regsvr32", "regsvr32.exe",
        "certutil", "certutil.exe",
        "bitsadmin", "bitsadmin.exe",
        "curl", "curl.exe",
        "bash", "bash.exe",
        "sh", "sh.exe",
        "wsl", "wsl.exe",
        "conhost", "conhost.exe"
    };

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly JsonSerializerOptions PresetJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _providersDir;
    private readonly List<ProviderDefinition> _providers = new();
    private readonly List<string> _loadWarnings = new();

    public string ProvidersDirectory => _providersDir;
    public IReadOnlyList<ProviderDefinition> All => _providers;
    public IReadOnlyList<string> LoadWarnings => _loadWarnings;

    public ProviderRegistry(string providersDirectory)
    {
        _providersDir = providersDirectory;
        Directory.CreateDirectory(_providersDir);
        if (IsProvidersDirectorySafe())
            EnsureExampleTemplateFile();
        Reload();
    }

    public static bool IsValidProviderId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && SafeProviderIdRegex().IsMatch(id.Trim());

    public bool IsProvidersDirectorySafe()
    {
        try
        {
            if (!Directory.Exists(_providersDir)) return false;
            var info = new DirectoryInfo(_providersDir);
            return !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return false;
        }
    }

    public sealed record ResolvedLaunchSpec(
        string NormalizedBinaryPath,
        IReadOnlyList<string> ExpandedArguments,
        WorkingDirectoryPolicy WorkingDirPolicy,
        EngineCapabilities Capabilities,
        IReadOnlyList<string> DynamicModelAllowList,
        IReadOnlyList<string> DynamicEffortAllowList);

    public static bool TryResolveLaunchSpec(
        ProviderDefinition def,
        ProviderUserSettings userCfg,
        out ResolvedLaunchSpec? spec,
        out string? error)
    {
        spec = null;
        error = null;

        var bin = ResolveBinaryPath(def, userCfg);
        if (string.IsNullOrWhiteSpace(bin))
        {
            error = $"未能解析 {def.DisplayName} 的可执行文件路径，请先安装 CLI 或在上方指定有效绝对路径。";
            return false;
        }

        IReadOnlyList<string> expandedArgs;
        try
        {
            expandedArgs = BuildEffectiveDriverArguments(def, userCfg);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        var dynamicModels = new List<string>();
        var dynamicEfforts = new List<string>();
        if (string.Equals(def.Driver.Trim(), "claude-stream-json", StringComparison.OrdinalIgnoreCase))
        {
            // Materialize the exact effective model & effort allowlists shared with ClaudeStreamJsonEngine.BuildCatalog (B1-R2)
            var effectiveModels = def.FallbackModels.Count > 0
                ? def.FallbackModels
                : ClaudeStreamJsonEngine.CreateDefaultModels();

            var customModel = userCfg.GetOption("customModel").Trim();
            if (!string.IsNullOrWhiteSpace(customModel))
            {
                if (!ClaudeStreamJsonEngine.IsValidCliModelId(customModel))
                {
                    error = $"自定义模型 ID 格式非法（不得以 '-' 开头且仅允许安全字符）：{customModel}";
                    return false;
                }
                dynamicModels.Add(customModel);
                if (def.Capabilities.SupportsEffort &&
                    !effectiveModels.Any(m => string.Equals(m.Id, customModel, StringComparison.Ordinal)))
                {
                    foreach (var eff in ClaudeStreamJsonEngine.DefaultEfforts)
                    {
                        if (!dynamicEfforts.Contains(eff, StringComparer.OrdinalIgnoreCase))
                            dynamicEfforts.Add(eff);
                    }
                }
            }

            foreach (var m in effectiveModels)
            {
                if (!ClaudeStreamJsonEngine.IsValidCliModelId(m.Id))
                {
                    error = $"预设 FallbackModels 包含非法模型 ID：{m.Id}";
                    return false;
                }
                if (!dynamicModels.Contains(m.Id, StringComparer.Ordinal))
                    dynamicModels.Add(m.Id);

                if (def.Capabilities.SupportsEffort)
                {
                    foreach (var eff in m.SupportedEfforts)
                    {
                        if (!ClaudeStreamJsonEngine.IsValidCliEffort(eff))
                        {
                            error = $"预设 SupportedEfforts 包含非法思考强度值：{eff}";
                            return false;
                        }
                        if (!dynamicEfforts.Contains(eff, StringComparer.OrdinalIgnoreCase))
                            dynamicEfforts.Add(eff);
                    }
                }
            }

            if (def.Capabilities.SupportsEffort && dynamicEfforts.Count == 0)
            {
                dynamicEfforts.AddRange(ClaudeStreamJsonEngine.DefaultEfforts);
            }
        }

        var normalizedBin = Path.GetFullPath(bin);
        var effectivePolicy = def.IsBuiltIn ? def.WorkingDirPolicy : WorkingDirectoryPolicy.IsolatedEmpty;
        spec = new ResolvedLaunchSpec(
            normalizedBin,
            expandedArgs,
            effectivePolicy,
            def.Capabilities,
            dynamicModels,
            dynamicEfforts);
        return true;
    }

    /// <summary>
    /// Computes the exact fixed driver prefix + expanded preset arguments so trust confirmation
    /// and actual process launch evaluate the exact same command line (B1-R2).
    /// </summary>
    private static IReadOnlyList<string> BuildEffectiveDriverArguments(ProviderDefinition def, ProviderUserSettings userCfg)
    {
        var expanded = BuildArguments(def, userCfg);
        return def.Driver.Trim().ToLowerInvariant() switch
        {
            "codex-app-server" => expanded.Count > 0 ? expanded : ["app-server", "-c", "features.apps=false"],
            "pi-rpc" => expanded.Count > 0 ? expanded : ["--mode", "rpc", "--no-session", "--no-tools", "--no-extensions"],
            "claude-stream-json" => [.. ClaudeStreamJsonEngine.BuildFixedSecurityPrefix(), .. expanded.Where(a => !string.IsNullOrWhiteSpace(a))],
            _ => expanded
        };
    }

    /// <summary>
    /// Computes an authorization fingerprint bound to the exact resolved binary path, expanded arguments,
    /// working directory policy, and sensitive capabilities so any drift invalidates prior trust (B1-R1).
    /// </summary>
    public static string ComputeLaunchFingerprint(ProviderDefinition def, ResolvedLaunchSpec spec)
    {
        var canonical = new
        {
            version = 3,
            id = def.Id.Trim().ToLowerInvariant(),
            driver = def.Driver.Trim().ToLowerInvariant(),
            binaryPath = spec.NormalizedBinaryPath.ToLowerInvariant(),
            arguments = spec.ExpandedArguments.ToArray(),
            workingDirPolicy = spec.WorkingDirPolicy.ToString(),
            capabilities = new
            {
                spec.Capabilities.SupportsImageInput,
                spec.Capabilities.SupportsEffort,
                spec.Capabilities.SupportsDynamicModelCatalog,
                spec.Capabilities.SupportsSessionReuse
            },
            dynamicModels = spec.DynamicModelAllowList.ToArray(),
            dynamicEfforts = spec.DynamicEffortAllowList.ToArray()
        };
        var json = JsonSerializer.Serialize(canonical);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    public static bool IsPresetTrusted(ProviderDefinition def, ProviderUserSettings? userCfg)
    {
        if (def.IsBuiltIn) return true;
        if (userCfg == null || string.IsNullOrWhiteSpace(userCfg.TrustedPresetHash)) return false;
        if (!TryResolveLaunchSpec(def, userCfg, out var spec, out _) || spec == null) return false;
        return string.Equals(userCfg.TrustedPresetHash, ComputeLaunchFingerprint(def, spec), StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPresetTrusted(ProviderDefinition def, AppSettings settings)
    {
        if (def.IsBuiltIn) return true;
        return settings.Providers.TryGetValue(def.Id, out var userCfg) && IsPresetTrusted(def, userCfg);
    }

    public static ResolvedLaunchSpec ResolveAndVerifyLaunchSpec(
        ProviderDefinition def,
        ProviderUserSettings userCfg)
    {
        if (!TryResolveLaunchSpec(def, userCfg, out var spec, out var err) || spec == null)
            throw new FileNotFoundException(err ?? $"未找到 {def.DisplayName} CLI 可执行文件。");

        // Verify trust directly against THIS exact resolved spec (single resolution, zero TOCTOU drift, B1-R2)
        if (!def.IsBuiltIn &&
            (string.IsNullOrWhiteSpace(userCfg.TrustedPresetHash) ||
             !string.Equals(userCfg.TrustedPresetHash, ComputeLaunchFingerprint(def, spec), StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"自定义预设「{def.DisplayName}」的实际启动路径、参数或配置已变更（或尚未授权），请先在设置页重新确认信任。");
        }

        return spec;
    }

    public ProviderDefinition? GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _providers.FirstOrDefault(p => string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<ProviderDefinition> GetEnabledProviders(AppSettings settings)
    {
        var enabled = _providers.Where(p => IsProviderEnabled(p, settings)).ToList();
        return enabled.Count > 0 ? enabled : _providers.Take(1).ToList();
    }

    public bool IsProviderEnabled(ProviderDefinition def, AppSettings settings)
    {
        // Custom presets MUST be explicitly enabled AND explicitly trusted by fingerprint (B1)
        if (!def.IsBuiltIn)
        {
            return settings.Providers.TryGetValue(def.Id, out var customCfg)
                && customCfg.Enabled
                && IsPresetTrusted(def, settings);
        }

        if (settings.Providers.TryGetValue(def.Id, out var userCfg))
            return userCfg.Enabled;

        // Never auto-enable optional built-in presets (e.g. Claude / Pi) silently on binary detection;
        // users must opt in explicitly after reviewing vendor ToS risk notices.
        return def.EnabledByDefault;
    }

    /// <summary>
    /// Returns a graded vendor ToS & account-risk notice for non-Codex built-in providers when the user opts in.
    /// </summary>
    public static bool TryGetBuiltInRiskNotice(string providerId, out string title, out string message)
    {
        switch (providerId.Trim().ToLowerInvariant())
        {
            case "antigravity":
                title = "启用 Antigravity (ACP) 风险提示";
                message = "🟡 风险分级：条款灰区（慎用主力付费号）\n\n" +
                          "• Google 2026-12 条款允许第三方 UI 包装未修改的 agy acp 与自定义 Agent（且违规仅停用 Antigravity 权限，不影响 Gmail/Drive 等 Google 主账号），但同时禁止“将 Antigravity 运行时改作外部推理后端的裸模型代理”。\n" +
                          "• 将编程 Agent 用于日常桌面翻译处于条款解释灰区，且账号终身仅有 1 次自动申诉机会。\n" +
                          "• 追求零风控建议优先使用 Codex，或在 agy 中配置自有 GEMINI_API_KEY (BYOK)。\n\n" +
                          "确认了解上述条款边界并继续启用 Antigravity 吗？";
                return true;
            case "claude-code":
                title = "启用 Claude Agent (CLI) 风险提示";
                message = "🟠 风险分级：中高政策与账号级风控\n\n" +
                          "• Anthropic 目前虽暂豁免个人登录未修改的 claude CLI 二进制使用订阅限额，但曾多次收紧第三方调用策略且保留随时调整或封禁权利。\n" +
                          "• 新注册账号、跨区 VPN 或高频调用可能触发自动化风控并导致整个 Claude.ai 账号被封，且申诉极易被拒。\n" +
                          "• 建议优先配置 ANTHROPIC_API_KEY (BYOK) 使用。\n\n" +
                          "确认了解上述风险并继续启用 Claude Agent 吗？";
                return true;
            case "pi":
                title = "启用 Pi Coding Agent (RPC) 高危合规警告";
                message = "🔴 风险分级：取决于你在 Pi 中配置的鉴权方式\n\n" +
                          "• 🟢 安全：在 Pi 中使用官方 API Key（OpenRouter / Anthropic API / Gemini API 等）或 OpenAI 官方授权登录。\n" +
                          "• 🔴 极高危（严禁）：切勿在 Pi 中通过订阅 OAuth 桥接登录 Claude Pro/Max 或 Google Antigravity/Gemini 个人订阅！该行为明确违反对应厂商 ToS，已有大量真实永封且申诉被拒案例。\n\n" +
                          "确认你的 Pi 仅使用合规 API Key / 授权登录并继续启用吗？";
                return true;
            default:
                title = string.Empty;
                message = string.Empty;
                return false;
        }
    }

    public void Reload()
    {
        _providers.Clear();
        _loadWarnings.Clear();

        var byId = new Dictionary<string, ProviderDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var builtIn in CreateBuiltInProviders())
        {
            byId[builtIn.Id] = builtIn;
        }

        LoadCustomPresetsFromDirectory(byId);
        _providers.AddRange(byId.Values);
    }

    private void LoadCustomPresetsFromDirectory(Dictionary<string, ProviderDefinition> target)
    {
        try
        {
            if (!IsProvidersDirectorySafe())
            {
                _loadWarnings.Add("providers 目录为符号链接/重解析点或不存在，出于安全已跳过加载自定义预设。");
                return;
            }

            foreach (var file in Directory.GetFiles(_providersDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                    {
                        _loadWarnings.Add($"已跳过符号链接预设文件：{Path.GetFileName(file)}");
                        continue;
                    }

                    var raw = File.ReadAllText(file);
                    var def = JsonSerializer.Deserialize<ProviderDefinition>(raw, PresetJsonOptions);
                    if (def == null)
                    {
                        _loadWarnings.Add($"预设 {Path.GetFileName(file)} 内容为空。");
                        continue;
                    }

                    var validationError = ValidateCustomDefinition(def);
                    if (validationError != null)
                    {
                        _loadWarnings.Add($"预设 {Path.GetFileName(file)} 无效：{validationError}");
                        continue;
                    }

                    var id = def.Id.Trim().ToLowerInvariant();
                    var expectedStem = Path.GetFileNameWithoutExtension(file);
                    if (!string.Equals(expectedStem, id, StringComparison.OrdinalIgnoreCase))
                    {
                        _loadWarnings.Add($"预设 {Path.GetFileName(file)} 的文件名与 id '{id}' 不一致，已跳过。");
                        continue;
                    }

                    if (target.ContainsKey(id))
                    {
                        _loadWarnings.Add($"预设 {Path.GetFileName(file)} 的 id '{id}' 与已有或内置预设冲突，已拒绝覆盖。");
                        continue;
                    }

                    var normalized = def with
                    {
                        Id = id,
                        Driver = def.Driver.Trim().ToLowerInvariant(),
                        WorkingDirPolicy = WorkingDirectoryPolicy.IsolatedEmpty, // Custom presets never enter app DataDirectory
                        EnabledByDefault = false, // Custom presets always start disabled until explicitly trusted
                        IsBuiltIn = false,
                        SourceFilePath = Path.GetFullPath(file)
                    };
                    target[normalized.Id] = normalized;
                }
                catch (Exception ex)
                {
                    _loadWarnings.Add($"解析预设 {Path.GetFileName(file)} 失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            _loadWarnings.Add($"扫描 providers 目录失败：{ex.Message}");
        }
    }

    public static string? ValidateCustomDefinition(ProviderDefinition def)
    {
        if (!IsValidProviderId(def.Id))
            return "id 须为 1–48 位小写字母/数字/下划线/短横线，且以字母或数字开头。";

        var id = def.Id.Trim().ToLowerInvariant();
        if (ReservedBuiltInIds.Contains(id))
            return $"id '{id}' 为内置保留标识，不允许被自定义预设覆盖。";

        if (string.IsNullOrWhiteSpace(def.DisplayName) || def.DisplayName.Trim().Length > 80)
            return "displayName 不能为空且长度不得超过 80 个字符。";

        if (string.IsNullOrWhiteSpace(def.Driver) || !SupportedDrivers.Contains(def.Driver.Trim()))
            return $"不支持的 driver '{def.Driver}'（仅支持：{string.Join(", ", SupportedDrivers)}）。";

        if (def.WorkingDirPolicy == WorkingDirectoryPolicy.TranslatorAgentWorkspace)
            return "自定义预设不允许使用 TranslatorAgentWorkspace（仅允许 IsolatedEmpty 隔离工作目录）。";

        if (def.BinaryCandidates.Count == 0 || def.BinaryCandidates.Count > 10)
            return "binaryCandidates 须包含 1–10 个可执行文件名或本地路径。";

        foreach (var cand in def.BinaryCandidates)
        {
            var err = ValidateCustomBinaryCandidate(cand);
            if (err != null) return err;
        }

        if (def.Arguments.Count > 32)
            return "arguments 数量不得超过 32 项。";

        foreach (var arg in def.Arguments)
        {
            if (arg.Length > 512) return "单条启动参数长度不得超过 512 个字符。";
        }

        if (def.ExtraFields.Count > 8)
            return "extraFields 数量不得超过 8 项。";

        foreach (var field in def.ExtraFields)
        {
            if (string.IsNullOrWhiteSpace(field.Key) || field.Key.Length > 48)
                return "extraFields.key 不能为空且不得超过 48 字符。";
            if (!string.IsNullOrWhiteSpace(field.ValidationPattern))
            {
                if (field.ValidationPattern.Length > 256)
                    return $"字段 '{field.Key}' 的校验正则过长（上限 256 字符）。";
                try
                {
                    _ = new Regex(field.ValidationPattern, RegexOptions.None, RegexTimeout);
                }
                catch (Exception ex)
                {
                    return $"字段 '{field.Key}' 的校验正则语法无效：{ex.Message}";
                }
            }
        }

        return null;
    }

    public static string? ValidateCustomBinaryCandidate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "binaryCandidates 不能包含空项。";

        var trimmed = raw.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            return $"出于安全考虑，不允许使用 UNC 网络路径：{trimmed}";

        var fileName = Path.GetFileName(trimmed.Replace('/', Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(fileName))
            return $"无效的可执行文件名：{trimmed}";

        if (DisallowedCustomInterpreters.Contains(fileName))
            return $"出于安全考虑，自定义预设禁止直接调用通用脚本解释器或系统宿主：{fileName}";

        return null;
    }

    public ProviderDefinition SaveCustomPreset(ProviderDefinition definition, bool allowOverwrite = false)
    {
        var err = ValidateCustomDefinition(definition);
        if (err != null) throw new ArgumentException(err);

        var normalized = definition with
        {
            Id = definition.Id.Trim().ToLowerInvariant(),
            DisplayName = definition.DisplayName.Trim(),
            ShortName = string.IsNullOrWhiteSpace(definition.ShortName) ? definition.DisplayName.Trim() : definition.ShortName.Trim(),
            Driver = definition.Driver.Trim().ToLowerInvariant(),
            WorkingDirPolicy = WorkingDirectoryPolicy.IsolatedEmpty,
            EnabledByDefault = false,
            IsBuiltIn = false
        };

        var json = JsonSerializer.Serialize(normalized, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        });

        return SaveCustomPresetJson(json, allowOverwrite);
    }

    public ProviderDefinition SaveCustomPresetJson(string rawJson, bool allowOverwrite = false)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            throw new ArgumentException("预设 JSON 内容不能为空。");

        var parsed = JsonSerializer.Deserialize<ProviderDefinition>(rawJson, PresetJsonOptions)
            ?? throw new ArgumentException("无法解析预设 JSON 内容。");

        var err = ValidateCustomDefinition(parsed);
        if (err != null) throw new ArgumentException(err);

        var id = parsed.Id.Trim().ToLowerInvariant();
        if (!allowOverwrite && GetById(id) != null)
            throw new InvalidOperationException($"已存在名为 '{id}' 的预设，请更换其他 ID。");

        var targetPath = ResolveSafePresetFilePath(id)
            ?? throw new InvalidOperationException("预设目录不安全或文件名非法，已拒绝写入。");

        if (File.Exists(targetPath) && File.GetAttributes(targetPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("目标预设文件为符号链接，已拒绝覆盖。");

        // Write exclusively to a unique temp file before atomic swap
        var tmpPath = Path.Combine(_providersDir, $".{id}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                sw.Write(rawJson.Trim() + Environment.NewLine);
            }
            File.Move(tmpPath, targetPath, overwrite: allowOverwrite);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }

        Reload();
        return GetById(id) ?? throw new InvalidOperationException("保存预设后未能重新加载。");
    }

    public bool DeleteCustomPreset(string providerId)
    {
        var def = GetById(providerId);
        if (def == null || def.IsBuiltIn) return false;

        var targetPath = ResolveSafePresetFilePath(def.Id);
        if (targetPath == null || !File.Exists(targetPath)) return false;
        if (!string.IsNullOrWhiteSpace(def.SourceFilePath) &&
            !string.Equals(Path.GetFullPath(def.SourceFilePath), targetPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (File.GetAttributes(targetPath).HasFlag(FileAttributes.ReparsePoint)) return false;

        File.Delete(targetPath);
        Reload();
        return true;
    }

    private string? ResolveSafePresetFilePath(string providerId)
    {
        if (!IsValidProviderId(providerId)) return null;
        Directory.CreateDirectory(_providersDir);
        if (!IsProvidersDirectorySafe()) return null;

        var rootFull = Path.GetFullPath(_providersDir);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;

        var candidate = Path.GetFullPath(Path.Combine(rootFull, providerId.Trim().ToLowerInvariant() + ".json"));
        if (!candidate.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) return null;
        return candidate;
    }

    public ITranslationEngine CreateEngine(string providerId, SettingsService settings, ProviderUserSettings? userSettingsOverride = null)
    {
        var def = GetById(providerId)
            ?? throw new InvalidOperationException($"未找到后端预设：{providerId}");

        var effectiveCfg = userSettingsOverride
            ?? (settings.Current.Providers.TryGetValue(def.Id, out var existing) ? existing : new ProviderUserSettings { Enabled = def.EnabledByDefault });

        if (!def.IsBuiltIn && !IsPresetTrusted(def, effectiveCfg))
            throw new InvalidOperationException($"自定义预设「{def.DisplayName}」尚未经过你的信任确认（或实际启动路径/参数已变化），请先在设置页启用并确认其启动命令。");

        return def.Driver.ToLowerInvariant() switch
        {
            "acp" => new GenericAcpEngine(def, settings, userSettingsOverride),
            "codex-app-server" => new CodexAppServerEngine(def, settings, userSettingsOverride),
            "claude-stream-json" => new ClaudeStreamJsonEngine(def, settings, userSettingsOverride),
            "pi-rpc" => new PiRpcEngine(def, settings, userSettingsOverride),
            _ => throw new NotSupportedException($"不支持的协议驱动：{def.Driver}")
        };
    }

    public static IReadOnlyList<string> BuildArguments(ProviderDefinition def, ProviderUserSettings userCfg)
    {
        var resolved = new List<string>(def.Arguments.Count);
        foreach (var rawArg in def.Arguments)
        {
            var arg = OptionPlaceholderRegex().Replace(rawArg, match =>
            {
                var key = match.Groups[1].Value;
                var field = def.ExtraFields.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase));
                var val = userCfg.GetOption(key, field?.DefaultValue ?? string.Empty).Trim();

                // Always enforce mandatory agentName safety guard regardless of custom ValidationPattern (W2)
                if (string.Equals(key, "agentName", StringComparison.OrdinalIgnoreCase) &&
                    !GenericAcpEngine.IsValidAgentName(val))
                {
                    throw new ArgumentException($"无效的自定义 Agent 名称（仅允许字母、数字、下划线和短横线）：{val}");
                }

                if (field != null && !string.IsNullOrWhiteSpace(field.ValidationPattern))
                {
                    if (!IsSafeRegexMatch(val, field.ValidationPattern))
                        throw new ArgumentException($"配置项 '{field.Label}' 的值无效：{val}");
                }

                return val;
            });

            resolved.Add(arg);
        }
        return resolved;
    }

    public static bool IsSafeRegexMatch(string input, string pattern)
    {
        try
        {
            return Regex.IsMatch(input, pattern, RegexOptions.None, RegexTimeout);
        }
        catch
        {
            return false;
        }
    }

    public static string? ResolveBinaryPath(ProviderDefinition def, ProviderUserSettings userCfg)
    {
        if (!string.IsNullOrWhiteSpace(userCfg.BinaryPath))
        {
            var expandedUser = ExpandKnownEnvVars(userCfg.BinaryPath.Trim());
            if (def.IsBuiltIn || ValidateCustomBinaryCandidate(expandedUser) == null)
            {
                if (Path.IsPathFullyQualified(expandedUser) && File.Exists(expandedUser))
                    return Path.GetFullPath(expandedUser);
            }
        }

        foreach (var candidate in def.BinaryCandidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var expanded = ExpandKnownEnvVars(candidate.Trim());
            if (!def.IsBuiltIn && ValidateCustomBinaryCandidate(expanded) != null)
                continue;

            if (Path.IsPathFullyQualified(expanded))
            {
                if (File.Exists(expanded)) return Path.GetFullPath(expanded);
            }
            else if (!expanded.Contains(Path.DirectorySeparatorChar) && !expanded.Contains(Path.AltDirectorySeparatorChar))
            {
                var onPath = FindOnPath(expanded);
                if (!string.IsNullOrEmpty(onPath)) return onPath;
            }
        }

        return null;
    }

    /// <summary>
    /// Allocates an isolated working directory for an engine instance (unique per lifecycle for IsolatedEmpty, W4).
    /// </summary>
    public static string CreateIsolatedWorkingDirectory(ProviderDefinition def, SettingsService settings)
    {
        if (def.IsBuiltIn && def.WorkingDirPolicy == WorkingDirectoryPolicy.TranslatorAgentWorkspace)
            return settings.WorkspaceRoot;

        var safeId = SafeDirSegmentRegex().Replace(def.Id.ToLowerInvariant(), "_");
        var dir = Path.Combine(Path.GetTempPath(), "AgentTranslate", "isolated_cwd", $"{safeId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void TryCleanupIsolatedWorkingDirectory(string? dir, SettingsService settings)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(settings.WorkspaceRoot), StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "AgentTranslate", "isolated_cwd"));
            var target = Path.GetFullPath(dir);
            if (target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
        catch { }
    }

    private static string ExpandKnownEnvVars(string raw)
    {
        return raw
            .Replace("%LOCALAPPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StringComparison.OrdinalIgnoreCase)
            .Replace("%APPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), StringComparison.OrdinalIgnoreCase)
            .Replace("%USERPROFILE%", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)
            .Replace('/', Path.DirectorySeparatorChar);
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
                if (Path.IsPathFullyQualified(full) && File.Exists(full))
                    return Path.GetFullPath(full);
            }
            catch { }
        }
        return null;
    }

    private void EnsureExampleTemplateFile()
    {
        try
        {
            var examplePath = Path.Combine(_providersDir, "kimi-acp.json.example");
            if (File.Exists(examplePath)) return;

            File.WriteAllText(examplePath, """
                // 复制此文件并重命名为 <id>.json（如 kimi-acp.json）即可接入新 CLI Agent（首次启用需在设置页确认执行路径与参数）。
                // 可选 driver: "acp" | "codex-app-server" | "claude-stream-json" | "pi-rpc"
                // 注意：文件名须与 id 一致；内置 ID (antigravity/codex/claude-code/pi) 不可覆盖。
                {
                  "id": "kimi-acp",
                  "displayName": "Kimi Code (ACP)",
                  "shortName": "Kimi",
                  "driver": "acp",
                  "binaryCandidates": [
                    "kimi.exe",
                    "kimi.cmd",
                    "%USERPROFILE%/.local/bin/kimi.exe"
                  ],
                  "arguments": ["acp"],
                  "workingDirPolicy": "IsolatedEmpty",
                  "capabilities": {
                    "supportsImageInput": true,
                    "supportsEffort": true,
                    "supportsDynamicModelCatalog": true,
                    "supportsSessionReuse": true
                  }
                }
                """);
        }
        catch { }
    }

    public static IReadOnlyList<ProviderDefinition> CreateBuiltInProviders() =>
    [
        new ProviderDefinition
        {
            Id = "antigravity",
            DisplayName = "Antigravity (ACP)",
            ShortName = "Antigravity",
            Driver = "acp",
            BinaryCandidates =
            [
                "%LOCALAPPDATA%/agy/bin/agy.exe",
                "%USERPROFILE%/.local/bin/agy.exe",
                "agy.exe",
                "agy.cmd"
            ],
            Arguments = ["acp", "--agent", "{option:agentName}", "--include-default-customizations=false"],
            WorkingDirPolicy = WorkingDirectoryPolicy.TranslatorAgentWorkspace,
            Capabilities = new EngineCapabilities(
                SupportsImageInput: true,
                SupportsEffort: true,
                SupportsDynamicModelCatalog: true,
                SupportsSessionReuse: true),
            PreferredModelSubstring = "hydrogen",
            ExtraFields =
            [
                new CustomOptionField(
                    Key: "agentName",
                    Label: "自定义 Agent 名称",
                    DefaultValue: "translator",
                    Placeholder: "translator",
                    ValidationPattern: @"^[A-Za-z0-9_-]{1,64}$")
            ],
            EnabledByDefault = true,
            IsBuiltIn = true
        },
        new ProviderDefinition
        {
            Id = "codex",
            DisplayName = "Codex / ChatGPT (App Server)",
            ShortName = "Codex",
            Driver = "codex-app-server",
            BinaryCandidates =
            [
                "codex.exe",
                "codex.cmd",
                "%APPDATA%/npm/codex.cmd",
                "%LOCALAPPDATA%/Programs/codex/codex.exe"
            ],
            Arguments = ["app-server", "-c", "features.apps=false"],
            WorkingDirPolicy = WorkingDirectoryPolicy.IsolatedEmpty,
            Capabilities = new EngineCapabilities(
                SupportsImageInput: true,
                SupportsEffort: true,
                SupportsDynamicModelCatalog: true,
                SupportsSessionReuse: true),
            EnabledByDefault = true,
            IsBuiltIn = true
        },
        new ProviderDefinition
        {
            Id = "claude-code",
            DisplayName = "Claude Agent (CLI stream-json)",
            ShortName = "Claude",
            Driver = "claude-stream-json",
            BinaryCandidates =
            [
                "claude.exe",
                "claude.cmd",
                "%USERPROFILE%/.local/bin/claude.exe",
                "%APPDATA%/npm/claude.cmd"
            ],
            Arguments = [],
            WorkingDirPolicy = WorkingDirectoryPolicy.IsolatedEmpty,
            Capabilities = new EngineCapabilities(
                SupportsImageInput: true,
                SupportsEffort: true,
                SupportsDynamicModelCatalog: false,
                SupportsSessionReuse: true),
            FallbackModels =
            [
                new ModelOption("claude-sonnet-4-6", "Claude Sonnet 4.6", ["low", "medium", "high"], "low"),
                new ModelOption("claude-haiku-4-5", "Claude Haiku 4.5", ["low", "medium", "high"], "low"),
                new ModelOption("claude-opus-4-6", "Claude Opus 4.6", ["low", "medium", "high"], "low")
            ],
            ExtraFields =
            [
                new CustomOptionField(
                    Key: "customModel",
                    Label: "自定义模型 ID",
                    DefaultValue: "",
                    Placeholder: "留空使用下方列表，如 claude-sonnet-4-6",
                    ValidationPattern: @"^[A-Za-z0-9._:-]{0,128}$")
            ],
            EnabledByDefault = false,
            IsBuiltIn = true
        },
        new ProviderDefinition
        {
            Id = "pi",
            DisplayName = "Pi Coding Agent (RPC)",
            ShortName = "Pi",
            Driver = "pi-rpc",
            BinaryCandidates =
            [
                "pi.exe",
                "pi.cmd",
                "%APPDATA%/npm/pi.cmd"
            ],
            Arguments = ["--mode", "rpc", "--no-session", "--no-tools", "--no-extensions"],
            WorkingDirPolicy = WorkingDirectoryPolicy.IsolatedEmpty,
            Capabilities = new EngineCapabilities(
                SupportsImageInput: true,
                SupportsEffort: true,
                SupportsDynamicModelCatalog: true,
                SupportsSessionReuse: true),
            EnabledByDefault = false,
            IsBuiltIn = true
        }
    ];

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,47}$", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex SafeProviderIdRegex();

    [GeneratedRegex(@"\{option:([A-Za-z0-9_-]+)\}", RegexOptions.Compiled)]
    private static partial Regex OptionPlaceholderRegex();

    [GeneratedRegex(@"[^a-z0-9_-]", RegexOptions.Compiled)]
    private static partial Regex SafeDirSegmentRegex();
}
