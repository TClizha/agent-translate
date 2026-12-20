using System.Windows;
using AgyTranslate.Models;
using AgyTranslate.Services;
using AgyTranslate.UI;
using WinForms = System.Windows.Forms;

namespace AgyTranslate;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private SettingsService? _settings;
    private HistoryCacheService? _cache;
    private EngineCoordinator? _coordinator;
    private UpdateService? _updater;
    private GlobalHotkeyService? _hotkeys;
    private TrayIconManager? _tray;
    private TranslatorPopupWindow? _popup;
    private SettingsWindow? _settingsWindow;
    private bool _capturingScreenshot;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Local\\AgentTranslate_SingleInstance_Mutex", out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "AgentTranslate 已在系统托盘运行中。",
                "AgentTranslate",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settings = new SettingsService();
        CodexAppServerEngine.PurgeStaleTempImages();
        _cache = new HistoryCacheService(_settings.DatabasePath, _settings.ThumbnailsDirectory);
        _cache.PurgeExpired(_settings.Current.CacheRetentionDays);

        _coordinator = new EngineCoordinator(_settings, _cache);
        _updater = new UpdateService();

        _popup = new TranslatorPopupWindow(_settings, _cache, _coordinator);
        _popup.SettingsRequested += OpenSettings;
        _popup.ProviderChangedExternally += id => _tray?.UpdateActiveProvider(id);

        var enabledProviders = _settings.Registry.GetEnabledProviders(_settings.Current);
        _tray = new TrayIconManager(enabledProviders, _settings.Current.ActiveProviderId);
        _tray.OpenPopupRequested += () => _popup.ShowAndFocus();
        _tray.ScreenshotRequested += () => _ = HandleScreenshotHotkeyAsync();
        _tray.ProviderSwitchRequested += id => _ = SwitchProviderFromTrayAsync(id);
        _tray.RestartBackendRequested += () => _ = RestartActiveBackendFromTrayAsync();
        _tray.CheckUpdatesRequested += () => _ = CheckForUpdatesInteractiveAsync(owner: null, silentWhenUpToDate: false);
        _tray.SettingsRequested += OpenSettings;
        _tray.ExitRequested += () => _ = ShutdownCleanlyAsync();

        _hotkeys = new GlobalHotkeyService();
        _hotkeys.TextHotkeyPressed += () => _ = HandleTextHotkeyAsync();
        _hotkeys.ScreenshotHotkeyPressed += () => _ = HandleScreenshotHotkeyAsync();

        var (_, _, err) = _hotkeys.RegisterHotkeys(_settings.Current.TextHotkey, _settings.Current.ScreenshotHotkey);
        if (!string.IsNullOrEmpty(err))
        {
            _tray.ShowBalloon("快捷键提示", err, WinForms.ToolTipIcon.Warning);
        }
        else
        {
            var modeTag = _settings.IsPortableMode ? "（便携模式）" : string.Empty;
            _tray.ShowBalloon(
                $"AgentTranslate 已就绪{modeTag}",
                $"划词翻译：{_settings.Current.TextHotkey}  |  截图翻译：{_settings.Current.ScreenshotHotkey}");
        }

        // Warm up active CLI backend in background only when it is BOTH enabled AND trusted (B1-R1)
        var startupProviderId = _settings.Current.ActiveProviderId;
        var startupDef = _settings.Registry.GetById(startupProviderId);
        if (startupDef != null &&
            _settings.Registry.IsProviderEnabled(startupDef, _settings.Current) &&
            ProviderRegistry.IsPresetTrusted(startupDef, _settings.Current))
        {
            var gen = _coordinator.SelectionGeneration;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _coordinator.EnsureConnectedAsync(startupProviderId, expectedGeneration: gen);
                }
                catch { }
            });
        }

        // Delayed background update check (never auto-installs without explicit user confirmation)
        if (_settings.Current.CheckUpdatesOnStartup)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(12));
                    await CheckForUpdatesSilentOnStartupAsync();
                }
                catch { }
            });
        }
    }

    private async Task CheckForUpdatesSilentOnStartupAsync()
    {
        if (_updater == null || _settings == null) return;
        var update = await _updater.CheckForUpdateAsync(_settings.IsPortableMode);
        if (update == null) return;
        if (string.Equals(_settings.Current.SkippedUpdateVersion, update.Version, StringComparison.OrdinalIgnoreCase))
            return;

        await Dispatcher.InvokeAsync(async () =>
        {
            await PromptAndApplyUpdateAsync(update, owner: null);
        });
    }

    private async Task CheckForUpdatesInteractiveAsync(Window? owner, bool silentWhenUpToDate)
    {
        if (_updater == null || _settings == null) return;
        try
        {
            var update = await _updater.CheckForUpdateAsync(_settings.IsPortableMode);
            if (update == null)
            {
                if (!silentWhenUpToDate)
                {
                    ShowMessage(owner, $"当前已是最新版本（v{UpdateService.GetCurrentVersion()}）。", "检查更新", MessageBoxImage.Information);
                }
                return;
            }

            await PromptAndApplyUpdateAsync(update, owner);
        }
        catch (Exception ex)
        {
            if (!silentWhenUpToDate)
            {
                ShowMessage(owner, $"检查更新失败：{ex.Message}", "检查更新", MessageBoxImage.Warning);
            }
        }
    }

    private async Task PromptAndApplyUpdateAsync(ReleaseUpdateInfo update, Window? owner)
    {
        if (_updater == null || _settings == null) return;

        var modeDesc = update.IsPortableAsset
            ? "绿色便携版（下载并校验 SHA-256 后自动替换主程序，严格保留 ./data/ 与 portable.flag）"
            : "用户级安装版（下载并校验 SHA-256 后启动安装向导覆盖升级，保留配置与历史）";

        var notesPreview = string.IsNullOrWhiteSpace(update.ReleaseNotes)
            ? "（详见 GitHub Release 页面）"
            : (update.ReleaseNotes.Length > 420 ? update.ReleaseNotes[..420] + "..." : update.ReleaseNotes);

        var msg = $"发现新版本 AgentTranslate v{update.Version}（当前 v{UpdateService.GetCurrentVersion()}）\n\n" +
                  $"升级方式：{modeDesc}\n\n" +
                  $"更新说明：\n{notesPreview}\n\n" +
                  "是否立即下载并校验 SHA-256 后升级？";

        var res = owner != null
            ? System.Windows.MessageBox.Show(owner, msg, "发现新版本", MessageBoxButton.YesNoCancel, MessageBoxImage.Information)
            : System.Windows.MessageBox.Show(msg, "发现新版本", MessageBoxButton.YesNoCancel, MessageBoxImage.Information);

        if (res == MessageBoxResult.No)
        {
            _settings.Current.SkippedUpdateVersion = update.Version;
            _settings.Save();
            return;
        }
        if (res != MessageBoxResult.Yes) return;

        try
        {
            _tray?.ShowBalloon("正在下载更新", $"正在下载并校验 {update.AssetName}...");
            var verifiedPath = await _updater.DownloadAndVerifyAsync(update);
            _updater.LaunchVerifiedUpgrade(update, verifiedPath);
            await ShutdownCleanlyAsync();
        }
        catch (Exception ex)
        {
            ShowMessage(owner, $"下载或校验更新失败：{ex.Message}\n\n你也可以手动前往：\n{update.ReleaseUrl}", "升级失败", MessageBoxImage.Error);
        }
    }

    private static void ShowMessage(Window? owner, string message, string title, MessageBoxImage icon)
    {
        if (owner != null && owner.IsVisible)
            System.Windows.MessageBox.Show(owner, message, title, MessageBoxButton.OK, icon);
        else
            System.Windows.MessageBox.Show(message, title, MessageBoxButton.OK, icon);
    }

    private async Task HandleTextHotkeyAsync()
    {
        if (_popup == null || _settings == null) return;
        try
        {
            var captured = await SelectionCaptureService.CaptureSelectionOrClipboardAsync(
                allowClipboardFallback: _settings.Current.FallbackToClipboardWhenNoSelection);
            if (captured == null)
            {
                _popup.ShowForManualInput();
                return;
            }

            if (captured.Kind == TranslationSourceKind.Image && captured.ImagePngBytes != null)
            {
                await _popup.TranslateImageAsync(captured.ImagePngBytes);
            }
            else if (!string.IsNullOrWhiteSpace(captured.Text))
            {
                await _popup.TranslateTextAsync(captured.Text);
            }
        }
        catch (Exception ex)
        {
            _tray?.ShowBalloon("取词失败", ex.Message, WinForms.ToolTipIcon.Error);
        }
    }

    private async Task HandleScreenshotHotkeyAsync()
    {
        if (_popup == null || _capturingScreenshot) return;
        _capturingScreenshot = true;
        try
        {
            var wasVisible = _popup.IsVisible;
            if (wasVisible)
            {
                _popup.Hide();
                await Task.Delay(70);
            }

            using var desktop = ScreenCaptureHelper.CaptureVirtualDesktop();
            var overlay = new RegionCaptureOverlay(desktop);
            var confirmed = overlay.ShowDialog();

            if (confirmed == true && overlay.Result != null)
            {
                await _popup.TranslateImageAsync(
                    overlay.Result.PngBytes,
                    bypassCache: false,
                    anchorPoint: overlay.Result.AnchorScreenPoint);
            }
        }
        catch (Exception ex)
        {
            _tray?.ShowBalloon("截图失败", ex.Message, WinForms.ToolTipIcon.Error);
        }
        finally
        {
            _capturingScreenshot = false;
        }
    }

    private async Task SwitchProviderFromTrayAsync(string providerId)
    {
        if (_coordinator == null || _popup == null) return;
        var label = _coordinator.GetDisplayLabel(providerId);
        var gen = _coordinator.BeginProviderSelection(providerId);
        _tray?.UpdateActiveProvider(providerId);
        _popup.SyncProviderSelection(providerId);
        var cached = _coordinator.GetCachedOrLiveCatalog(providerId);
        if (cached != null) _popup.ApplyCatalog(cached);

        try
        {
            var catalog = await _coordinator.EnsureConnectedAsync(providerId, backgroundRefreshIfWarm: true, expectedGeneration: gen);
            if (_coordinator.IsCurrentSelection(providerId, gen))
                _tray?.ShowBalloon("已切换后端", $"{label} 已就绪（{catalog.Models.Count} 个模型可用）");
        }
        catch (Exception ex)
        {
            if (_coordinator.IsCurrentSelection(providerId, gen))
                _tray?.ShowBalloon("切换后端失败", ex.Message, WinForms.ToolTipIcon.Error);
        }
    }

    private async Task RestartActiveBackendFromTrayAsync()
    {
        if (_coordinator == null) return;
        try
        {
            var providerId = _coordinator.ActiveProviderId;
            var label = _coordinator.GetDisplayLabel(providerId);
            var catalog = await _coordinator.RestartAndRefreshAsync(providerId);
            _tray?.ShowBalloon("后端已重启", $"{label} 已重新拉取 {catalog.Models.Count} 个模型");
        }
        catch (Exception ex)
        {
            _tray?.ShowBalloon("重启后端失败", ex.Message, WinForms.ToolTipIcon.Error);
        }
    }

    private void OpenSettings()
    {
        if (_settings == null || _cache == null || _hotkeys == null || _coordinator == null || _popup == null) return;
        if (_settingsWindow != null && _settingsWindow.IsVisible)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(
            _settings,
            _cache,
            _coordinator,
            (textKey, shotKey) =>
            {
                var (tOk, sOk, err) = _hotkeys.RegisterHotkeys(textKey, shotKey);
                return (tOk && sOk, err);
            },
            owner => CheckForUpdatesInteractiveAsync(owner, silentWhenUpToDate: false));

        if (_popup.IsVisible) _settingsWindow.Owner = _popup;
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        if (_settingsWindow.ShowDialog() == true)
        {
            var target = _settings.Current.DefaultProviderId;
            var gen = _coordinator.BeginProviderSelection(target);
            var enabledProviders = _settings.Registry.GetEnabledProviders(_settings.Current);
            _tray?.RebuildProviders(enabledProviders, target);
            _popup.ReloadProviders();

            var cached = _coordinator.GetCachedOrLiveCatalog(target);
            if (cached != null) _popup.ApplyCatalog(cached);

            _ = Task.Run(async () =>
            {
                try
                {
                    await _coordinator.DisposeAllEnginesAsync();
                    var def = _settings.Registry.GetById(target);
                    if (def != null &&
                        _settings.Registry.IsProviderEnabled(def, _settings.Current) &&
                        ProviderRegistry.IsPresetTrusted(def, _settings.Current))
                    {
                        await _coordinator.EnsureConnectedAsync(target, backgroundRefreshIfWarm: false, expectedGeneration: gen);
                    }
                }
                catch { }
            });
        }
    }

    private async Task ShutdownCleanlyAsync()
    {
        _hotkeys?.Dispose();
        _tray?.Dispose();
        if (_coordinator != null)
        {
            await _coordinator.DisposeAsync();
        }
        _cache?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
