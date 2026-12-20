using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using AgyTranslate.Models;
using AgyTranslate.Services;

namespace AgyTranslate.UI;

public partial class SettingsWindow : Window
{
    private readonly SettingsService _settings;
    private readonly HistoryCacheService _cache;
    private readonly EngineCoordinator _coordinator;
    private readonly Func<string, string, (bool ok, string? error)> _applyHotkeys;
    private readonly Func<Window, Task>? _checkUpdatesCallback;

    private readonly Dictionary<string, ProviderUserSettings> _stagedProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModelCatalog?> _catalogs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, System.Windows.Controls.TextBox> _activeExtraBoxes = new(StringComparer.OrdinalIgnoreCase);

    private ProviderDefinition? _currentEditingProvider;
    private bool _suppressEvents;

    public SettingsWindow(
        SettingsService settings,
        HistoryCacheService cache,
        EngineCoordinator coordinator,
        Func<string, string, (bool ok, string? error)> applyHotkeys,
        Func<Window, Task>? checkUpdatesCallback = null)
    {
        InitializeComponent();
        _settings = settings;
        _cache = cache;
        _coordinator = coordinator;
        _applyHotkeys = applyHotkeys;
        _checkUpdatesCallback = checkUpdatesCallback;

        var s = _settings.Current;
        SeedStagedProviders();
        BindProviderSelectors(s.DefaultProviderId, s.DefaultProviderId);

        TextHotkeyBox.Text = s.TextHotkey;
        ScreenshotHotkeyBox.Text = s.ScreenshotHotkey;
        CacheDaysBox.Text = s.CacheRetentionDays.ToString();
        MaxTurnsBox.Text = s.MaxTurnsPerSession.ToString();
        FollowMouseCheck.IsChecked = s.FollowMouse;
        LaunchAtStartupCheck.IsChecked = StartupService.IsEnabled();
        FallbackClipboardCheck.IsChecked = s.FallbackToClipboardWhenNoSelection;
        CheckUpdatesStartupCheck.IsChecked = s.CheckUpdatesOnStartup;

        VersionLabel.Text = $"v{UpdateService.GetCurrentVersion()}";

        if (_settings.Registry.LoadWarnings.Count > 0)
        {
            SetHint(_settings.Registry.LoadWarnings[0], isError: true);
        }

        UpdateCacheCount();
        MaxHeight = Math.Max(460, SystemParameters.WorkArea.Height - 40);
        SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                int dark = 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            }
            catch { }
        };
    }

    private void SeedStagedProviders()
    {
        foreach (var def in _settings.Registry.All)
        {
            if (_stagedProviders.ContainsKey(def.Id)) continue;

            if (_settings.Current.Providers.TryGetValue(def.Id, out var existing))
            {
                _stagedProviders[def.Id] = new ProviderUserSettings
                {
                    Enabled = existing.Enabled,
                    BinaryPath = existing.BinaryPath,
                    DefaultModel = existing.DefaultModel,
                    DefaultEffort = existing.DefaultEffort,
                    TrustedPresetHash = existing.TrustedPresetHash,
                    RiskNoticeAcknowledged = existing.RiskNoticeAcknowledged,
                    ExtraOptions = new Dictionary<string, string>(existing.ExtraOptions, StringComparer.OrdinalIgnoreCase)
                };
            }
            else
            {
                var cfg = new ProviderUserSettings
                {
                    Enabled = _settings.Registry.IsProviderEnabled(def, _settings.Current),
                    DefaultEffort = "low"
                };
                foreach (var field in def.ExtraFields)
                {
                    cfg.ExtraOptions[field.Key] = field.DefaultValue;
                }
                _stagedProviders[def.Id] = cfg;
            }
        }
    }

    private void BindProviderSelectors(string? selectedDefaultId, string? selectedConfigId)
    {
        _suppressEvents = true;
        try
        {
            var all = _settings.Registry.All.ToList();
            ConfigureProviderCombo.ItemsSource = all;

            var configTarget = all.FirstOrDefault(p => string.Equals(p.Id, selectedConfigId, StringComparison.OrdinalIgnoreCase))
                ?? all.FirstOrDefault();
            ConfigureProviderCombo.SelectedItem = configTarget;

            RefreshDefaultProviderCombo(selectedDefaultId);
        }
        finally
        {
            _suppressEvents = false;
        }

        if (ConfigureProviderCombo.SelectedItem is ProviderDefinition def)
        {
            LoadProviderCard(def);
        }
    }

    private void RefreshDefaultProviderCombo(string? preferredId)
    {
        var enabled = _settings.Registry.All
            .Where(p => _stagedProviders.TryGetValue(p.Id, out var cfg) ? cfg.Enabled : p.EnabledByDefault)
            .ToList();
        if (enabled.Count == 0 && _settings.Registry.All.Count > 0)
            enabled.Add(_settings.Registry.All[0]);

        var prevSelected = (DefaultProviderCombo.SelectedItem as ProviderDefinition)?.Id ?? preferredId;
        DefaultProviderCombo.ItemsSource = enabled;
        DefaultProviderCombo.SelectedItem = enabled.FirstOrDefault(p => string.Equals(p.Id, prevSelected, StringComparison.OrdinalIgnoreCase))
            ?? enabled.FirstOrDefault();
    }

    private void StashCurrentProviderCard()
    {
        if (_currentEditingProvider == null) return;
        if (!_stagedProviders.TryGetValue(_currentEditingProvider.Id, out var cfg)) return;

        cfg.Enabled = ProviderEnabledCheck.IsChecked == true;
        cfg.BinaryPath = ProviderBinaryPathBox.Text.Trim();

        if (ProviderModelCombo.SelectedItem is ModelOption opt)
            cfg.DefaultModel = opt.Id;
        if (ProviderEffortCombo.SelectedItem is string eff)
            cfg.DefaultEffort = eff;

        foreach (var (key, box) in _activeExtraBoxes)
        {
            cfg.SetOption(key, box.Text.Trim());
        }
    }

    private void LoadProviderCard(ProviderDefinition def)
    {
        _suppressEvents = true;
        try
        {
            _currentEditingProvider = def;
            if (!_stagedProviders.TryGetValue(def.Id, out var cfg))
            {
                cfg = new ProviderUserSettings { Enabled = def.EnabledByDefault };
                _stagedProviders[def.Id] = cfg;
            }

            ProviderEnabledCheck.IsChecked = cfg.Enabled;
            var trustTag = def.IsBuiltIn
                ? "内置预设"
                : (IsStagedPresetTrusted(def, cfg) ? "自定义 · 已信任" : "自定义 · 待确认信任");
            var imgTag = def.Capabilities.SupportsImageInput ? "识图" : "纯文本";
            ProviderMetaLabel.Text = $"驱动: {def.Driver} · {imgTag} · {trustTag}";
            DeleteProviderBtn.Visibility = def.IsBuiltIn ? Visibility.Collapsed : Visibility.Visible;

            ProviderBinaryPathBox.Text = cfg.BinaryPath;
            var detected = ProviderRegistry.ResolveBinaryPath(def, cfg);
            BinaryDetectHint.Text = detected != null
                ? $"自动探测：{detected}"
                : "未自动检测到 CLI（请确认已安装，或直接在上方填写绝对路径）";

            var catalog = _catalogs.TryGetValue(def.Id, out var cachedInDlg) && cachedInDlg != null
                ? cachedInDlg
                : _coordinator.GetCachedOrLiveCatalog(def.Id);
            if (catalog == null && def.FallbackModels.Count > 0)
            {
                var efforts = def.Capabilities.SupportsEffort
                    ? def.FallbackModels.SelectMany(m => m.SupportedEfforts).Distinct().ToList()
                    : new List<string>();
                catalog = new ModelCatalog(def.Id, def.FallbackModels, efforts, def.FallbackModels[0].Id, efforts.FirstOrDefault() ?? string.Empty);
            }

            PopulateProviderModels(def, cfg, catalog);
            BuildExtraFields(def, cfg);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void BuildExtraFields(ProviderDefinition def, ProviderUserSettings cfg)
    {
        ExtraFieldsPanel.Children.Clear();
        _activeExtraBoxes.Clear();

        foreach (var field in def.ExtraFields)
        {
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = new TextBlock
            {
                Text = field.Label,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(label, 0);

            var box = new System.Windows.Controls.TextBox
            {
                Text = cfg.GetOption(field.Key, field.DefaultValue),
                ToolTip = field.Placeholder
            };
            Grid.SetColumn(box, 1);

            grid.Children.Add(label);
            grid.Children.Add(box);
            ExtraFieldsPanel.Children.Add(grid);
            _activeExtraBoxes[field.Key] = box;
        }
    }

    private void PopulateProviderModels(ProviderDefinition def, ProviderUserSettings cfg, ModelCatalog? catalog)
    {
        _catalogs[def.Id] = catalog;

        var options = new List<ModelOption>();
        if (catalog is { Models.Count: > 0 })
        {
            options.AddRange(catalog.Models);
        }

        if (!string.IsNullOrWhiteSpace(cfg.DefaultModel) && !options.Any(m => m.Id == cfg.DefaultModel))
        {
            options.Insert(0, new ModelOption(cfg.DefaultModel, cfg.DefaultModel, ["low", "medium", "high"], cfg.DefaultEffort));
        }

        if (options.Count == 0)
        {
            var placeholderText = def.Capabilities.SupportsDynamicModelCatalog
                ? "自动（点右侧 ↻ 拉取列表）"
                : "默认模型";
            options.Add(new ModelOption(string.Empty, placeholderText, ["low", "medium", "high"], "low"));
        }

        ProviderModelCombo.ItemsSource = options;
        var matchedModel = options.FirstOrDefault(m => m.Id == cfg.DefaultModel)
            ?? options.FirstOrDefault(m => m.Id == catalog?.DefaultModelId)
            ?? options[0];
        ProviderModelCombo.SelectedItem = matchedModel;

        PopulateEfforts(def, matchedModel, catalog, cfg.DefaultEffort);
    }

    private void PopulateEfforts(ProviderDefinition def, ModelOption? model, ModelCatalog? catalog, string preferred)
    {
        if (!def.Capabilities.SupportsEffort)
        {
            ProviderEffortCombo.IsEnabled = false;
            ProviderEffortCombo.ItemsSource = new[] { "无" };
            ProviderEffortCombo.SelectedIndex = 0;
            return;
        }

        ProviderEffortCombo.IsEnabled = true;
        var list = model?.SupportedEfforts is { Count: > 0 }
            ? model.SupportedEfforts
            : (catalog?.GlobalEfforts is { Count: > 0 } ? catalog.GlobalEfforts : ["low", "medium", "high"]);

        ProviderEffortCombo.ItemsSource = list;
        ProviderEffortCombo.SelectedItem = list.FirstOrDefault(e => string.Equals(e, preferred, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(e => e == "low")
            ?? list[0];
    }

    private void OnConfigureProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        StashCurrentProviderCard();
        if (ConfigureProviderCombo.SelectedItem is ProviderDefinition def)
        {
            LoadProviderCard(def);
        }
    }

    private static bool IsStagedPresetTrusted(ProviderDefinition def, ProviderUserSettings cfg) =>
        ProviderRegistry.IsPresetTrusted(def, cfg);

    private bool ConfirmTrustForCustomPreset(ProviderDefinition def, ProviderUserSettings cfg)
    {
        if (def.IsBuiltIn || IsStagedPresetTrusted(def, cfg)) return true;

        // Require exact executable resolution BEFORE granting trust (B1-R1)
        if (!ProviderRegistry.TryResolveLaunchSpec(def, cfg, out var spec, out var err) || spec == null)
        {
            SetHint(err ?? $"未找到 {def.DisplayName} 的可执行文件，请先填写有效的 CLI 绝对路径后再启用。", isError: true);
            return false;
        }

        var argsText = spec.ExpandedArguments.Count > 0 ? string.Join(" ", spec.ExpandedArguments) : "（无附加参数）";
        var capsText = $"识图={(spec.Capabilities.SupportsImageInput ? "开" : "关")} / 会话复用={(spec.Capabilities.SupportsSessionReuse ? "开" : "关")}";
        var dynamicNote = string.Equals(def.Driver, "claude-stream-json", StringComparison.OrdinalIgnoreCase)
            ? $"\n• 允许动态追加的 --model 范围：{string.Join(", ", spec.DynamicModelAllowList)}" +
              $"\n• 允许动态追加的 --effort 范围：{(spec.DynamicEffortAllowList.Count > 0 ? string.Join(", ", spec.DynamicEffortAllowList) : "（未启用）")}"
            : string.Empty;
        var msg = $"自定义预设「{def.DisplayName}」将启动以下本地可执行程序：\n\n" +
                  $"• 协议驱动：{def.Driver}\n" +
                  $"• 解析后的实际路径：{spec.NormalizedBinaryPath}\n" +
                  $"• 展开后的启动参数：{argsText}{dynamicNote}\n" +
                  $"• 权限能力：{capsText}\n" +
                  $"• 工作目录：独立临时隔离目录（{spec.WorkingDirPolicy}）\n\n" +
                  "请仅在确认该程序路径与参数完全可信时继续（若后续修改路径、参数或模型白名单需重新确认）。\n" +
                  "是否信任并允许 AgentTranslate 启动此预设？";

        var result = System.Windows.MessageBox.Show(
            this,
            msg,
            "确认信任自定义预设",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            cfg.TrustedPresetHash = ProviderRegistry.ComputeLaunchFingerprint(def, spec);
            var imgTag = def.Capabilities.SupportsImageInput ? "识图" : "纯文本";
            ProviderMetaLabel.Text = $"驱动: {def.Driver} · {imgTag} · 自定义 · 已信任";
            return true;
        }

        return false;
    }

    private void OnProviderEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _currentEditingProvider == null) return;
        StashCurrentProviderCard();
        var def = _currentEditingProvider;
        var cfg = _stagedProviders[def.Id];

        if (cfg.Enabled)
        {
            if (!def.IsBuiltIn && !ConfirmTrustForCustomPreset(def, cfg))
            {
                _suppressEvents = true;
                try
                {
                    cfg.Enabled = false;
                    ProviderEnabledCheck.IsChecked = false;
                }
                finally
                {
                    _suppressEvents = false;
                }
                SetHint($"已取消启用未信任的自定义预设「{def.DisplayName}」", isError: false);
            }
            else if (def.IsBuiltIn &&
                     !cfg.RiskNoticeAcknowledged &&
                     ProviderRegistry.TryGetBuiltInRiskNotice(def.Id, out var riskTitle, out var riskMsg))
            {
                var ack = System.Windows.MessageBox.Show(
                    this,
                    riskMsg,
                    riskTitle,
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (ack == MessageBoxResult.Yes)
                {
                    cfg.RiskNoticeAcknowledged = true;
                }
                else
                {
                    _suppressEvents = true;
                    try
                    {
                        cfg.Enabled = false;
                        ProviderEnabledCheck.IsChecked = false;
                    }
                    finally
                    {
                        _suppressEvents = false;
                    }
                    SetHint($"已取消启用「{def.DisplayName}」", isError: false);
                }
            }
        }

        RefreshDefaultProviderCombo((DefaultProviderCombo.SelectedItem as ProviderDefinition)?.Id);
    }

    private void OnProviderModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _currentEditingProvider == null) return;
        if (ProviderModelCombo.SelectedItem is ModelOption opt)
        {
            var cur = ProviderEffortCombo.SelectedItem as string ?? "low";
            _catalogs.TryGetValue(_currentEditingProvider.Id, out var cat);
            PopulateEfforts(_currentEditingProvider, opt, cat, cur);
        }
    }

    private async void OnRefreshProviderModelsClick(object sender, RoutedEventArgs e)
    {
        if (_currentEditingProvider == null) return;
        StashCurrentProviderCard();

        var def = _currentEditingProvider;
        var staged = _stagedProviders[def.Id];
        if (!ConfirmTrustForCustomPreset(def, staged))
        {
            SetHint($"拉取模型前须先确认信任自定义预设「{def.DisplayName}」", isError: true);
            return;
        }

        RefreshModelsBtn.IsEnabled = false;
        SetHint($"正在连接 {def.CompactLabel} 并拉取模型列表...", isError: false);
        try
        {
            // Isolated throwaway probe engine — never enters warm pool and never mutates live settings (W3-R1)
            var catalog = await _coordinator.ProbeCatalogForSettingsAsync(def.Id, staged);
            _suppressEvents = true;
            try
            {
                PopulateProviderModels(def, staged, catalog);
            }
            finally
            {
                _suppressEvents = false;
            }
            SetHint($"已拉取 {def.CompactLabel} 的 {catalog.Models.Count} 个可用模型", isError: false, isSuccess: true);
        }
        catch (Exception ex)
        {
            SetHint($"拉取 {def.CompactLabel} 失败：{ex.Message}", isError: true);
        }
        finally
        {
            RefreshModelsBtn.IsEnabled = true;
        }
    }

    private void OnAddProviderClick(object sender, RoutedEventArgs e)
    {
        StashCurrentProviderCard();
        var dlg = new AddProviderDialog(_settings.Registry) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.CreatedProvider != null)
        {
            var created = dlg.CreatedProvider;
            // New custom presets start disabled & untrusted until explicitly confirmed by the user (B1)
            _stagedProviders[created.Id] = new ProviderUserSettings
            {
                Enabled = false,
                TrustedPresetHash = null,
                DefaultEffort = created.Capabilities.SupportsEffort ? "low" : string.Empty
            };
            var prevDefault = (DefaultProviderCombo.SelectedItem as ProviderDefinition)?.Id;
            BindProviderSelectors(prevDefault, created.Id);
            SetHint($"已导入预设「{created.DisplayName}」（默认禁用）；勾选「启用」并确认启动命令后即可使用", isError: false, isSuccess: true);
        }
    }

    private void OnDeleteProviderClick(object sender, RoutedEventArgs e)
    {
        if (_currentEditingProvider == null || _currentEditingProvider.IsBuiltIn) return;
        var target = _currentEditingProvider;
        var confirm = System.Windows.MessageBox.Show(
            this,
            $"确定删除自定义预设「{target.DisplayName}」（{target.Id}.json）吗？",
            "删除预设",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        if (_settings.Registry.DeleteCustomPreset(target.Id))
        {
            _stagedProviders.Remove(target.Id);
            _settings.Current.Providers.Remove(target.Id);
            BindProviderSelectors(_settings.Current.DefaultProviderId, _settings.Registry.All.FirstOrDefault()?.Id);
            SetHint($"已删除自定义预设「{target.DisplayName}」", isError: false, isSuccess: true);
        }
    }

    private void OnOpenProvidersFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _settings.ProvidersDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            SetHint($"无法打开预设目录：{ex.Message}", isError: true);
        }
    }

    private void OnReloadPresetsClick(object sender, RoutedEventArgs e)
    {
        StashCurrentProviderCard();
        var prevDefault = (DefaultProviderCombo.SelectedItem as ProviderDefinition)?.Id;
        var prevConfig = _currentEditingProvider?.Id;

        _settings.Registry.Reload();
        SeedStagedProviders();
        BindProviderSelectors(prevDefault, prevConfig);

        if (_settings.Registry.LoadWarnings.Count > 0)
            SetHint(_settings.Registry.LoadWarnings[0], isError: true);
        else
            SetHint($"已重载 {_settings.Registry.All.Count} 个后端预设（含自定义 JSON）", isError: false, isSuccess: true);
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (_checkUpdatesCallback == null) return;
        CheckUpdateBtn.IsEnabled = false;
        try
        {
            await _checkUpdatesCallback(this);
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
        }
    }

    private void UpdateCacheCount()
    {
        CacheCountLabel.Text = $"当前 {_cache.GetTotalCount()} 条";
    }

    private void SetHint(string text, bool isError, bool isSuccess = false)
    {
        HintLabel.Foreground = isError
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113))
            : isSuccess
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248))
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184));
        HintLabel.Text = text;
    }

    private void OnHotkeyBoxPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.TextBox box) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None && !GlobalHotkeyService.IsAllowedSingleKey(key))
        {
            SetHint("普通字母/数字键需搭配 Ctrl/Alt/Shift；单键支持 F1~F24、Insert、Pause、ScrollLock、PrintScreen、小键盘运算符", isError: true);
            return;
        }

        HintLabel.Text = string.Empty;
        box.Text = GlobalHotkeyService.FormatHotkey(mods, key);
    }

    private void OnClearCacheClick(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            this,
            "确定清空全部历史记录与本地翻译缓存吗？",
            "确认清空",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
            _cache.ClearAll();
            UpdateCacheCount();
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        StashCurrentProviderCard();

        var textHotkey = TextHotkeyBox.Text.Trim();
        var shotHotkey = ScreenshotHotkeyBox.Text.Trim();
        if (string.Equals(textHotkey, shotHotkey, StringComparison.OrdinalIgnoreCase))
        {
            SetHint("两个快捷键不能相同", isError: true);
            return;
        }

        var (ok, err) = _applyHotkeys(textHotkey, shotHotkey);
        if (!ok)
        {
            SetHint(err ?? "快捷键注册失败", isError: true);
            return;
        }

        // Validate all staged provider extra fields with bounded regex timeout (W2) + resolved-launch trust check (B1-R1)
        foreach (var def in _settings.Registry.All)
        {
            if (!_stagedProviders.TryGetValue(def.Id, out var cfg)) continue;
            if (!def.IsBuiltIn && cfg.Enabled && !IsStagedPresetTrusted(def, cfg))
            {
                if (!ConfirmTrustForCustomPreset(def, cfg))
                {
                    SetHint($"自定义预设「{def.DisplayName}」的实际路径或参数已变更且尚未重新确认信任，无法保存启用。", isError: true);
                    return;
                }
            }
            foreach (var field in def.ExtraFields)
            {
                var val = cfg.GetOption(field.Key, field.DefaultValue).Trim();
                if (string.Equals(field.Key, "agentName", StringComparison.OrdinalIgnoreCase) &&
                    !GenericAcpEngine.IsValidAgentName(val))
                {
                    SetHint($"{def.CompactLabel} 的「{field.Label}」仅允许字母、数字、下划线和短横线（1–64 位）", isError: true);
                    return;
                }
                if (!string.IsNullOrWhiteSpace(field.ValidationPattern) &&
                    !ProviderRegistry.IsSafeRegexMatch(val, field.ValidationPattern))
                {
                    SetHint($"{def.CompactLabel} 的「{field.Label}」格式无效：{val}", isError: true);
                    return;
                }
            }
        }

        var wantStartup = LaunchAtStartupCheck.IsChecked == true;
        var currentStartup = StartupService.IsEnabled();
        if (wantStartup != currentStartup)
        {
            var (startupOk, startupErr) = StartupService.SetEnabled(wantStartup);
            if (!startupOk)
            {
                SetHint(startupErr ?? "设置开机自启失败", isError: true);
                return;
            }
        }

        var s = _settings.Current;

        foreach (var (id, staged) in _stagedProviders)
        {
            var dst = s.GetOrCreateProvider(id, staged.Enabled);
            dst.Enabled = staged.Enabled;
            dst.BinaryPath = staged.BinaryPath;
            dst.DefaultModel = staged.DefaultModel;
            dst.DefaultEffort = staged.DefaultEffort;
            dst.TrustedPresetHash = staged.TrustedPresetHash;
            dst.RiskNoticeAcknowledged = staged.RiskNoticeAcknowledged;
            dst.ExtraOptions = new Dictionary<string, string>(staged.ExtraOptions, StringComparer.OrdinalIgnoreCase);

            s.SetSelectedModel(id, staged.DefaultModel);
            s.SetSelectedEffort(id, staged.DefaultEffort);
        }

        if (DefaultProviderCombo.SelectedItem is ProviderDefinition defProvider)
        {
            s.DefaultProviderId = defProvider.Id;
            s.ActiveProviderId = defProvider.Id;
        }

        s.TextHotkey = textHotkey;
        s.ScreenshotHotkey = shotHotkey;
        if (int.TryParse(CacheDaysBox.Text, out var days) && days >= 1) s.CacheRetentionDays = days;
        if (int.TryParse(MaxTurnsBox.Text, out var turns) && turns >= 2) s.MaxTurnsPerSession = turns;
        s.FollowMouse = FollowMouseCheck.IsChecked == true;
        s.FallbackToClipboardWhenNoSelection = FallbackClipboardCheck.IsChecked == true;
        s.CheckUpdatesOnStartup = CheckUpdatesStartupCheck.IsChecked == true;

        _settings.Save();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
