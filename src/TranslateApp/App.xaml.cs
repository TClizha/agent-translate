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
        _popup = new TranslatorPopupWindow(_settings, _cache, _coordinator);
        _popup.SettingsRequested += OpenSettings;
        _popup.ProviderChangedExternally += p => _tray?.UpdateActiveProvider(p);

        _tray = new TrayIconManager(_settings.Current.ActiveProvider);
        _tray.OpenPopupRequested += () => _popup.ShowAndFocus();
        _tray.ScreenshotRequested += () => _ = HandleScreenshotHotkeyAsync();
        _tray.ProviderSwitchRequested += provider => _ = SwitchProviderFromTrayAsync(provider);
        _tray.RestartBackendRequested += () => _ = RestartActiveBackendFromTrayAsync();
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

        // Warm up active CLI backend in background so first hotkey is instant
        _ = Task.Run(async () =>
        {
            try
            {
                await _coordinator.EnsureConnectedAsync(_settings.Current.ActiveProvider);
            }
            catch
            {
                // Will surface readable error when user opens popup or triggers translation
            }
        });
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

    private async Task SwitchProviderFromTrayAsync(ProviderKind provider)
    {
        if (_coordinator == null || _popup == null) return;
        _tray?.UpdateActiveProvider(provider);
        _popup.SyncProviderSelection(provider);
        try
        {
            var catalog = await _coordinator.EnsureConnectedAsync(provider, backgroundRefreshIfWarm: true);
            _tray?.ShowBalloon("已切换后端", $"{provider} 已就绪（{catalog.Models.Count} 个模型可用）");
        }
        catch (Exception ex)
        {
            _tray?.ShowBalloon("切换后端失败", ex.Message, WinForms.ToolTipIcon.Error);
        }
    }

    private async Task RestartActiveBackendFromTrayAsync()
    {
        if (_coordinator == null) return;
        try
        {
            var provider = _coordinator.ActiveProvider;
            var catalog = await _coordinator.RestartAndRefreshAsync(provider);
            _tray?.ShowBalloon("后端已重启", $"{provider} 已重新拉取 {catalog.Models.Count} 个模型");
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
            });
        if (_popup.IsVisible) _settingsWindow.Owner = _popup;
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        if (_settingsWindow.ShowDialog() == true)
        {
            var target = _settings.Current.DefaultProvider;
            _tray?.UpdateActiveProvider(target);
            _popup.SyncProviderSelection(target);
            var cached = _coordinator.GetCachedOrLiveCatalog(target);
            if (cached != null) _popup.ApplyCatalog(cached);
            _ = Task.Run(async () =>
            {
                try { await _coordinator.EnsureConnectedAsync(target, backgroundRefreshIfWarm: false); }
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
