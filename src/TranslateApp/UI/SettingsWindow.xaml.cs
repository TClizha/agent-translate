using System.Runtime.InteropServices;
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

    private ModelCatalog? _agyCatalog;
    private ModelCatalog? _codexCatalog;
    private bool _suppressEvents;

    public SettingsWindow(
        SettingsService settings,
        HistoryCacheService cache,
        EngineCoordinator coordinator,
        Func<string, string, (bool ok, string? error)> applyHotkeys)
    {
        InitializeComponent();
        _settings = settings;
        _cache = cache;
        _coordinator = coordinator;
        _applyHotkeys = applyHotkeys;

        var s = _settings.Current;

        SelectDefaultProvider(s.DefaultProvider);
        PopulateProviderModels(ProviderKind.Antigravity, _coordinator.GetCachedOrLiveCatalog(ProviderKind.Antigravity));
        PopulateProviderModels(ProviderKind.Codex, _coordinator.GetCachedOrLiveCatalog(ProviderKind.Codex));

        TextHotkeyBox.Text = s.TextHotkey;
        ScreenshotHotkeyBox.Text = s.ScreenshotHotkey;
        AgyPathBox.Text = string.IsNullOrWhiteSpace(s.AntigravityBinaryPath)
            ? (_settings.ResolveAgyBinary() ?? string.Empty)
            : s.AntigravityBinaryPath;
        AgentNameBox.Text = s.AntigravityAgentName;
        CodexPathBox.Text = string.IsNullOrWhiteSpace(s.CodexBinaryPath)
            ? (_settings.ResolveCodexBinary() ?? string.Empty)
            : s.CodexBinaryPath;
        CacheDaysBox.Text = s.CacheRetentionDays.ToString();
        MaxTurnsBox.Text = s.MaxTurnsPerSession.ToString();
        FollowMouseCheck.IsChecked = s.FollowMouse;
        LaunchAtStartupCheck.IsChecked = StartupService.IsEnabled();
        FallbackClipboardCheck.IsChecked = s.FallbackToClipboardWhenNoSelection;

        UpdateCacheCount();
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 40);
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

    private void SelectDefaultProvider(ProviderKind provider)
    {
        foreach (ComboBoxItem item in DefaultProviderCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), provider.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                DefaultProviderCombo.SelectedItem = item;
                break;
            }
        }
    }

    private void PopulateProviderModels(ProviderKind provider, ModelCatalog? catalog)
    {
        _suppressEvents = true;
        try
        {
            var modelCombo = provider == ProviderKind.Antigravity ? AgyModelCombo : CodexModelCombo;
            var effortCombo = provider == ProviderKind.Antigravity ? AgyEffortCombo : CodexEffortCombo;

            if (provider == ProviderKind.Antigravity) _agyCatalog = catalog;
            else _codexCatalog = catalog;

            var savedModel = _settings.Current.GetDefaultModel(provider);
            var savedEffort = _settings.Current.GetDefaultEffort(provider);

            var options = new List<ModelOption>();
            if (catalog is { Models.Count: > 0 })
            {
                options.AddRange(catalog.Models);
            }

            if (!string.IsNullOrWhiteSpace(savedModel) && !options.Any(m => m.Id == savedModel))
            {
                options.Insert(0, new ModelOption(savedModel, savedModel, ["low", "medium", "high"], savedEffort));
            }

            if (options.Count == 0)
            {
                options.Add(new ModelOption(string.Empty, "自动（点右侧 ↻ 拉取列表）", ["low", "medium", "high"], "low"));
            }

            modelCombo.ItemsSource = options;
            var matchedModel = options.FirstOrDefault(m => m.Id == savedModel)
                ?? options.FirstOrDefault(m => m.Id == catalog?.DefaultModelId)
                ?? options[0];
            modelCombo.SelectedItem = matchedModel;

            PopulateEfforts(effortCombo, matchedModel, catalog, savedEffort);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private static void PopulateEfforts(System.Windows.Controls.ComboBox effortCombo, ModelOption? model, ModelCatalog? catalog, string preferred)
    {
        var list = model?.SupportedEfforts is { Count: > 0 }
            ? model.SupportedEfforts
            : (catalog?.GlobalEfforts is { Count: > 0 } ? catalog.GlobalEfforts : ["low", "medium", "high"]);

        effortCombo.ItemsSource = list;
        effortCombo.SelectedItem = list.FirstOrDefault(e => string.Equals(e, preferred, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(e => e == "low")
            ?? list[0];
    }

    private void OnAgyModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (AgyModelCombo.SelectedItem is ModelOption opt)
        {
            var cur = AgyEffortCombo.SelectedItem as string ?? _settings.Current.AntigravityThoughtLevel;
            PopulateEfforts(AgyEffortCombo, opt, _agyCatalog, cur);
        }
    }

    private void OnCodexModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (CodexModelCombo.SelectedItem is ModelOption opt)
        {
            var cur = CodexEffortCombo.SelectedItem as string ?? _settings.Current.CodexReasoningEffort;
            PopulateEfforts(CodexEffortCombo, opt, _codexCatalog, cur);
        }
    }

    private async void OnRefreshAgyModelsClick(object sender, RoutedEventArgs e)
    {
        await RefreshModelsInSettingsAsync(ProviderKind.Antigravity, RefreshAgyBtn);
    }

    private async void OnRefreshCodexModelsClick(object sender, RoutedEventArgs e)
    {
        await RefreshModelsInSettingsAsync(ProviderKind.Codex, RefreshCodexBtn);
    }

    private async Task RefreshModelsInSettingsAsync(ProviderKind provider, System.Windows.Controls.Button btn)
    {
        btn.IsEnabled = false;
        HintLabel.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184));
        HintLabel.Text = $"正在拉取 {provider} 模型列表...";
        try
        {
            var catalog = await _coordinator.FetchCatalogForSettingsAsync(provider);
            PopulateProviderModels(provider, catalog);
            HintLabel.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
            HintLabel.Text = $"已拉取 {provider} 的 {catalog.Models.Count} 个可用模型";
        }
        catch (Exception ex)
        {
            HintLabel.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113));
            HintLabel.Text = $"拉取 {provider} 失败：{ex.Message}";
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private void UpdateCacheCount()
    {
        CacheCountLabel.Text = $"当前 {_cache.GetTotalCount()} 条";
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
            HintLabel.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113));
            HintLabel.Text = "普通字母/数字键需搭配 Ctrl/Alt/Shift；单键支持 F1~F24、Insert、Pause、ScrollLock、PrintScreen、小键盘运算符";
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
        var textHotkey = TextHotkeyBox.Text.Trim();
        var shotHotkey = ScreenshotHotkeyBox.Text.Trim();
        if (string.Equals(textHotkey, shotHotkey, StringComparison.OrdinalIgnoreCase))
        {
            HintLabel.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113));
            HintLabel.Text = "两个快捷键不能相同";
            return;
        }

        var (ok, err) = _applyHotkeys(textHotkey, shotHotkey);
        if (!ok)
        {
            HintLabel.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113));
            HintLabel.Text = err ?? "快捷键注册失败";
            return;
        }

        var agentName = string.IsNullOrWhiteSpace(AgentNameBox.Text) ? "translator" : AgentNameBox.Text.Trim();
        if (!AntigravityAcpEngine.IsValidAgentName(agentName))
        {
            HintLabel.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113));
            HintLabel.Text = "Agent 名称仅允许字母、数字、下划线和短横线（1–64 位）";
            return;
        }

        var wantStartup = LaunchAtStartupCheck.IsChecked == true;
        var currentStartup = StartupService.IsEnabled();
        if (wantStartup != currentStartup)
        {
            var (startupOk, startupErr) = StartupService.SetEnabled(wantStartup);
            if (!startupOk)
            {
                HintLabel.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 113, 113));
                HintLabel.Text = startupErr ?? "设置开机自启失败";
                return;
            }
        }

        var s = _settings.Current;

        if (DefaultProviderCombo.SelectedItem is ComboBoxItem provItem &&
            Enum.TryParse<ProviderKind>(provItem.Tag?.ToString(), out var defProvider))
        {
            s.DefaultProvider = defProvider;
            s.ActiveProvider = defProvider;
        }

        if (AgyModelCombo.SelectedItem is ModelOption agyOpt)
            s.SetDefaultModel(ProviderKind.Antigravity, agyOpt.Id);
        if (AgyEffortCombo.SelectedItem is string agyEff)
            s.SetDefaultEffort(ProviderKind.Antigravity, agyEff);

        if (CodexModelCombo.SelectedItem is ModelOption codexOpt)
            s.SetDefaultModel(ProviderKind.Codex, codexOpt.Id);
        if (CodexEffortCombo.SelectedItem is string codexEff)
            s.SetDefaultEffort(ProviderKind.Codex, codexEff);

        s.TextHotkey = textHotkey;
        s.ScreenshotHotkey = shotHotkey;
        s.AntigravityBinaryPath = AgyPathBox.Text.Trim();
        s.AntigravityAgentName = agentName;
        s.CodexBinaryPath = CodexPathBox.Text.Trim();
        if (int.TryParse(CacheDaysBox.Text, out var days) && days >= 1) s.CacheRetentionDays = days;
        if (int.TryParse(MaxTurnsBox.Text, out var turns) && turns >= 2) s.MaxTurnsPerSession = turns;
        s.FollowMouse = FollowMouseCheck.IsChecked == true;
        s.FallbackToClipboardWhenNoSelection = FallbackClipboardCheck.IsChecked == true;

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
