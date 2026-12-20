using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgyTranslate.Models;
using AgyTranslate.Services;
using WinForms = System.Windows.Forms;

namespace AgyTranslate.UI;

public partial class TranslatorPopupWindow : Window
{
    private readonly SettingsService _settings;
    private readonly HistoryCacheService _cache;
    private readonly EngineCoordinator _coordinator;

    private int _suppressEventsDepth;
    private bool IsSuppressingEvents => _suppressEventsDepth > 0;
    private bool _historyOpen;
    private bool _isTranslating;
    private bool _showingMathView;
    private string _rawTranslatedText = string.Empty;
    private TranslationRequest? _lastRequest;
    private DateTime _ignoreDeactivateUntil = DateTime.MinValue;

    public event Action? SettingsRequested;
    public event Action<string>? ProviderChangedExternally;

    public TranslatorPopupWindow(
        SettingsService settings,
        HistoryCacheService cache,
        EngineCoordinator coordinator)
    {
        InitializeComponent();
        _settings = settings;
        _cache = cache;
        _coordinator = coordinator;

        Width = Math.Max(420, _settings.Current.WindowWidth);
        Height = Math.Max(300, _settings.Current.WindowHeight);
        UpdatePinVisual();
        SyncTargetLanguageSelection();
        ReloadProviders();

        // Immediately hydrate model dropdown from local SWR cache on startup
        var initialCatalog = _coordinator.GetCachedOrLiveCatalog(_settings.Current.ActiveProviderId);
        if (initialCatalog != null) ApplyCatalog(initialCatalog);

        _coordinator.CatalogUpdated += catalog => Dispatcher.Invoke(() => ApplyCatalog(catalog));
        _coordinator.StatusChanged += status => Dispatcher.Invoke(() =>
        {
            if (!_isTranslating) StatusText.Text = status;
        });

        SourceInitialized += (_, _) => ApplyNativeWin11Chrome();

        SizeChanged += (_, _) =>
        {
            if (!_historyOpen && WindowState == WindowState.Normal)
            {
                _settings.Current.WindowWidth = Width;
                _settings.Current.WindowHeight = Height;
            }
        };
        LocationChanged += (_, _) =>
        {
            if (IsVisible && WindowState == WindowState.Normal)
            {
                _settings.Current.WindowLeft = Left;
                _settings.Current.WindowTop = Top;
            }
        };
    }

    public void ShowAndFocus(System.Drawing.Point? anchorPhysicalPoint = null)
    {
        _ignoreDeactivateUntil = DateTime.UtcNow.AddMilliseconds(350);

        // Only reposition when newly popping up from hidden state and not pinned
        if (!IsVisible && !_settings.Current.PinWindow)
        {
            PositionWindow(anchorPhysicalPoint);
        }

        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        Topmost = true;
        Activate();
        Focus();
    }

    public void ShowForManualInput(System.Drawing.Point? anchorPhysicalPoint = null)
    {
        ShowAndFocus(anchorPhysicalPoint);
        SourceImagePreview.Visibility = Visibility.Collapsed;
        SourceImagePreview.Source = null;
        SourceTextBox.Visibility = Visibility.Visible;
        SourceHeaderLabel.Text = BuildTextSourceHint();
        SourceTextBox.Focus();
        SourceTextBox.SelectAll();
        if (!_isTranslating)
        {
            StatusText.Text = $"未检测到选中文本 · 划词后直接按 {_settings.Current.TextHotkey}，或在此输入按 Enter 翻译";
        }
    }

    private string BuildTextSourceHint() =>
        $"划词后直接按 {_settings.Current.TextHotkey} 自动翻译 · 手动输入按 Enter（Shift+Enter 换行）";

    public void HidePopup()
    {
        _settings.Save();
        Hide();
    }

    public void ReloadProviders()
    {
        _suppressEventsDepth++;
        try
        {
            var enabled = _settings.Registry.GetEnabledProviders(_settings.Current);
            ProviderCombo.ItemsSource = enabled;
            SyncProviderSelection(_settings.Current.ActiveProviderId);
        }
        finally
        {
            _suppressEventsDepth--;
        }
    }

    public void SyncProviderSelection(string providerId)
    {
        _suppressEventsDepth++;
        try
        {
            if (ProviderCombo.ItemsSource is IEnumerable<ProviderDefinition> items)
            {
                var matched = items.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase))
                    ?? items.FirstOrDefault();
                ProviderCombo.SelectedItem = matched;
                if (matched != null)
                {
                    EffortCombo.Visibility = matched.Capabilities.SupportsEffort ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }
        finally
        {
            _suppressEventsDepth--;
        }
    }

    public void ApplyCatalog(ModelCatalog catalog)
    {
        // Never allow a late-arriving catalog from a previously abandoned provider to hijack UI selection (B5)
        if (!string.Equals(catalog.ProviderId, _settings.Current.ActiveProviderId, StringComparison.OrdinalIgnoreCase))
            return;

        _suppressEventsDepth++;
        try
        {
            SyncProviderSelection(catalog.ProviderId);

            ModelCombo.ItemsSource = catalog.Models;
            var savedModel = _settings.Current.GetSelectedModel(catalog.ProviderId);
            ModelOption? matchedModel;
            if (string.IsNullOrWhiteSpace(savedModel))
            {
                // Only auto-select default when no explicit model was chosen yet (B4-R2)
                matchedModel = catalog.Models.FirstOrDefault(m => m.Id == catalog.DefaultModelId)
                    ?? catalog.Models.FirstOrDefault();
            }
            else
            {
                // If user's explicit model is missing from the refreshed catalog, DO NOT silently switch to another model/provider (B4-R2)
                matchedModel = catalog.Models.FirstOrDefault(m => string.Equals(m.Id, savedModel, StringComparison.Ordinal));
                if (matchedModel == null && !_isTranslating)
                {
                    StatusText.Text = $"原选模型 ({savedModel}) 已不可用，请在上方重新选择模型";
                }
            }
            ModelCombo.SelectedItem = matchedModel;

            RefreshEffortOptions(matchedModel, catalog);
        }
        finally
        {
            _suppressEventsDepth--;
        }
    }

    public async Task TranslateTextAsync(string text, bool bypassCache = false, System.Drawing.Point? anchorPoint = null)
    {
        ShowAndFocus(anchorPoint);

        SourceImagePreview.Visibility = Visibility.Collapsed;
        SourceImagePreview.Source = null;
        SourceTextBox.Visibility = Visibility.Visible;
        SourceTextBox.Text = text;
        SourceHeaderLabel.Text = BuildTextSourceHint();

        var req = new TranslationRequest(
            Kind: TranslationSourceKind.Text,
            Text: text,
            ImagePngBytes: null,
            TargetLanguage: _settings.Current.TargetLanguage,
            BypassCache: bypassCache);

        await ExecuteTranslationAsync(req);
    }

    public async Task TranslateImageAsync(byte[] pngBytes, bool bypassCache = false, System.Drawing.Point? anchorPoint = null)
    {
        ShowAndFocus(anchorPoint);

        SourceTextBox.Visibility = Visibility.Collapsed;
        SourceImagePreview.Visibility = Visibility.Visible;
        SourceImagePreview.Source = LoadBitmapImage(pngBytes);
        SourceHeaderLabel.Text = "截图多模态翻译";

        var req = new TranslationRequest(
            Kind: TranslationSourceKind.Image,
            Text: null,
            ImagePngBytes: pngBytes,
            TargetLanguage: _settings.Current.TargetLanguage,
            BypassCache: bypassCache);

        await ExecuteTranslationAsync(req);
    }

    private async Task ExecuteTranslationAsync(TranslationRequest req)
    {
        _lastRequest = req;
        _isTranslating = true;
        _rawTranslatedText = string.Empty;
        ShowPlainResultView(string.Empty, hasMathToggle: false);
        LoadingBar.Visibility = Visibility.Visible;
        RetranslateButton.IsEnabled = false;
        CopyButton.Content = "📋 复制";

        var provider = (ProviderCombo.SelectedItem as ProviderDefinition)?.Id ?? _settings.Current.ActiveProviderId;
        var providerLabel = _coordinator.GetDisplayLabel(provider);
        var model = (ModelCombo.SelectedItem as ModelOption)?.Id ?? _settings.Current.GetSelectedModel(provider);
        var effort = (EffortCombo.SelectedItem as string) ?? _settings.Current.GetSelectedEffort(provider);
        StatusText.Text = req.BypassCache
            ? $"正在使用 {model} ({effort}) 重新翻译..."
            : $"正在翻译 ({providerLabel})...";

        try
        {
            var result = await _coordinator.TranslateAsync(
                req,
                delta => Dispatcher.BeginInvoke(() =>
                {
                    ResultTextBox.AppendText(delta);
                    ResultTextBox.ScrollToEnd();
                }),
                explicitProviderId: provider,
                explicitModelId: model,
                explicitEffort: effort);

            var finalText = !string.IsNullOrEmpty(result.TranslatedText)
                ? result.TranslatedText
                : ResultTextBox.Text.Trim();
            DisplayFinalResult(finalText);

            if (result.FromCache)
            {
                StatusText.Text = $"⚡ 缓存命中 ({result.ElapsedMs} ms) · 原模型 {result.ModelId}";
            }
            else
            {
                var ttft = result.TtftMs.HasValue ? $"{result.TtftMs.Value / 1000.0:F2}s / " : string.Empty;
                var tok = result.Usage != null ? $" · {result.Usage.InputTokens}t" : string.Empty;
                var effortTag = string.IsNullOrWhiteSpace(result.Effort) ? string.Empty : $" ({result.Effort})";
                StatusText.Text = $"{result.ModelId}{effortTag} · {ttft}{result.ElapsedMs / 1000.0:F2}s{tok}";
            }

            if (_historyOpen) ReloadHistoryList();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已切换为新翻译任务";
        }
        catch (NotSupportedException ex)
        {
            ShowPlainResultView($"{ex.Message}\n\n提示：请在左上角切换到支持识图的后端后，直接点击右下角「🔄 重翻」，无需重新截图。", hasMathToggle: false);
            StatusText.Text = "当前后端不支持截图 · 切换后端后点「重翻」即可";
        }
        catch (Exception ex)
        {
            ShowPlainResultView($"翻译失败：\n{ex.Message}", hasMathToggle: false);
            StatusText.Text = "发生错误（请检查 CLI 登录或路径设置）";
        }
        finally
        {
            _isTranslating = false;
            LoadingBar.Visibility = Visibility.Collapsed;
            RetranslateButton.IsEnabled = true;
        }
    }

    private void DisplayFinalResult(string finalText)
    {
        _rawTranslatedText = finalText;
        ResultTextBox.Text = finalText;

        if (MathMarkdownRenderer.ContainsMathOrRichMarkdown(finalText))
        {
            ResultMathViewer.Document = MathMarkdownRenderer.Render(finalText);
            _showingMathView = true;
            ResultTextBox.Visibility = Visibility.Collapsed;
            ResultMathViewer.Visibility = Visibility.Visible;
            ToggleMathViewButton.Visibility = Visibility.Visible;
            ToggleMathViewButton.Content = "LaTeX 源码";
        }
        else
        {
            ShowPlainResultView(finalText, hasMathToggle: false);
        }
    }

    private void ShowPlainResultView(string text, bool hasMathToggle)
    {
        _showingMathView = false;
        ResultTextBox.Text = text;
        ResultMathViewer.Visibility = Visibility.Collapsed;
        ResultTextBox.Visibility = Visibility.Visible;
        ToggleMathViewButton.Visibility = hasMathToggle ? Visibility.Visible : Visibility.Collapsed;
        if (hasMathToggle) ToggleMathViewButton.Content = "公式渲染";
    }

    private void OnToggleMathViewClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_rawTranslatedText)) return;
        if (_showingMathView)
        {
            ShowPlainResultView(_rawTranslatedText, hasMathToggle: true);
        }
        else
        {
            ResultMathViewer.Document = MathMarkdownRenderer.Render(_rawTranslatedText);
            _showingMathView = true;
            ResultTextBox.Visibility = Visibility.Collapsed;
            ResultMathViewer.Visibility = Visibility.Visible;
            ToggleMathViewButton.Content = "LaTeX 源码";
        }
    }

    private void RefreshEffortOptions(ModelOption? model, ModelCatalog? catalog)
    {
        var provider = catalog?.ProviderId ?? _settings.Current.ActiveProviderId;
        var def = _settings.Registry.GetById(provider);
        var supportsEffort = def?.Capabilities.SupportsEffort ?? true;

        var list = model?.SupportedEfforts is { Count: > 0 }
            ? model.SupportedEfforts
            : (catalog?.GlobalEfforts ?? []);

        if (!supportsEffort || list.Count == 0)
        {
            EffortCombo.Visibility = Visibility.Collapsed;
            EffortCombo.ItemsSource = null;
            return;
        }

        EffortCombo.Visibility = Visibility.Visible;
        EffortCombo.ItemsSource = list;
        var savedEffort = _settings.Current.GetSelectedEffort(provider);
        EffortCombo.SelectedItem = list.FirstOrDefault(e => string.Equals(e, savedEffort, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(e => e == "low")
            ?? list.FirstOrDefault();
    }

    private async void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressingEvents) return;
        if (ProviderCombo.SelectedItem is not ProviderDefinition def) return;

        var provider = def.Id;
        var label = def.CompactLabel;
        var gen = _coordinator.BeginProviderSelection(provider);
        ProviderChangedExternally?.Invoke(provider);

        EffortCombo.Visibility = def.Capabilities.SupportsEffort ? Visibility.Visible : Visibility.Collapsed;

        // 0ms SWR: immediately populate dropdown with cached or live catalog without spawning idle CLI subprocesses
        var cachedOrLive = _coordinator.GetCachedOrLiveCatalog(provider);
        if (cachedOrLive != null)
        {
            ApplyCatalog(cachedOrLive);
            StatusText.Text = _coordinator.IsInWarmPool(provider)
                ? $"已瞬切至 {label}"
                : $"已切换至 {label}（下次翻译时按需连接）";
            return;
        }

        // Static-catalog providers (e.g. Claude / fallback-only presets) can populate immediately without spawning a process
        if (!def.Capabilities.SupportsDynamicModelCatalog && def.FallbackModels.Count > 0)
        {
            try
            {
                var staticCatalog = await _coordinator.EnsureConnectedAsync(provider, backgroundRefreshIfWarm: false, expectedGeneration: gen);
                if (_coordinator.IsCurrentSelection(provider, gen))
                {
                    ApplyCatalog(staticCatalog);
                    StatusText.Text = $"已切换至 {label}（下次翻译时按需启动）";
                }
            }
            catch (Exception ex)
            {
                if (_coordinator.IsCurrentSelection(provider, gen))
                    StatusText.Text = $"切换 {label} 失败：{ex.Message}";
            }
            return;
        }

        ModelCombo.ItemsSource = null;
        EffortCombo.ItemsSource = null;

        LoadingBar.Visibility = Visibility.Visible;
        StatusText.Text = $"首次连接 {label} 并同步模型列表...";

        try
        {
            var catalog = await _coordinator.EnsureConnectedAsync(provider, backgroundRefreshIfWarm: false, expectedGeneration: gen);
            if (!_coordinator.IsCurrentSelection(provider, gen)) return;

            ApplyCatalog(catalog);
            StatusText.Text = $"已切换到 {label}（{catalog.Models.Count} 个模型可用）";
        }
        catch (Exception ex)
        {
            if (_coordinator.IsCurrentSelection(provider, gen))
                StatusText.Text = $"切换 {label} 失败：{ex.Message}";
        }
        finally
        {
            if (!_isTranslating && _coordinator.IsCurrentSelection(provider, gen))
                LoadingBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressingEvents) return;
        if (ModelCombo.SelectedItem is not ModelOption opt) return;

        var provider = _settings.Current.ActiveProviderId;
        _settings.Current.SetSelectedModel(provider, opt.Id);

        _suppressEventsDepth++;
        try
        {
            RefreshEffortOptions(opt, _coordinator.CurrentCatalog);
            if (EffortCombo.SelectedItem is string eff)
                _settings.Current.SetSelectedEffort(provider, eff);
        }
        finally
        {
            _suppressEventsDepth--;
        }
    }

    private void OnEffortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressingEvents) return;
        if (EffortCombo.SelectedItem is not string eff) return;

        var provider = _settings.Current.ActiveProviderId;
        _settings.Current.SetSelectedEffort(provider, eff);
    }

    private void OnTargetLangChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressingEvents) return;
        if (TargetLangCombo.SelectedItem is not ComboBoxItem item) return;
        var lang = item.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(lang)) return;

        _settings.Current.TargetLanguage = lang;
        _settings.Save();
    }

    private void SyncTargetLanguageSelection()
    {
        _suppressEventsDepth++;
        try
        {
            foreach (ComboBoxItem item in TargetLangCombo.Items)
            {
                if (string.Equals(item.Tag?.ToString(), _settings.Current.TargetLanguage, StringComparison.OrdinalIgnoreCase))
                {
                    TargetLangCombo.SelectedItem = item;
                    break;
                }
            }
            if (TargetLangCombo.SelectedIndex < 0) TargetLangCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressEventsDepth--;
        }
    }

    private async void OnRetranslateClick(object sender, RoutedEventArgs e)
    {
        if (_lastRequest == null)
        {
            var manual = SourceTextBox.Text.Trim();
            if (!string.IsNullOrEmpty(manual))
                await TranslateTextAsync(manual, bypassCache: true);
            return;
        }

        var updated = _lastRequest with
        {
            Text = _lastRequest.Kind == TranslationSourceKind.Text ? SourceTextBox.Text.Trim() : null,
            TargetLanguage = _settings.Current.TargetLanguage,
            BypassCache = true
        };
        await ExecuteTranslationAsync(updated);
    }

    private async void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var text = !string.IsNullOrWhiteSpace(_rawTranslatedText)
            ? _rawTranslatedText.Trim()
            : ResultTextBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            System.Windows.Clipboard.SetText(text);
            CopyButton.Content = "✓ 已复制";
            await Task.Delay(1200);
            CopyButton.Content = "📋 复制";
        }
        catch { }
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        _settings.Current.PinWindow = !_settings.Current.PinWindow;
        _settings.Save();
        UpdatePinVisual();
    }

    private void UpdatePinVisual()
    {
        PinButton.Background = _settings.Current.PinWindow
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235))
            : System.Windows.Media.Brushes.Transparent;
        PinButton.ToolTip = _settings.Current.PinWindow ? "已钉住（点击取消）" : "钉住置顶（失焦不自动隐藏）";
    }

    private void OnToggleHistoryClick(object sender, RoutedEventArgs e)
    {
        _historyOpen = !_historyOpen;
        if (_historyOpen)
        {
            HistoryDrawer.Visibility = Visibility.Visible;
            HistoryColumn.Width = new GridLength(255);
            Width = Math.Max(Width + 255, 720);
            ReloadHistoryList();
        }
        else
        {
            HistoryDrawer.Visibility = Visibility.Collapsed;
            HistoryColumn.Width = new GridLength(0);
            Width = Math.Max(420, _settings.Current.WindowWidth);
        }
    }

    private void ReloadHistoryList()
    {
        HistoryList.ItemsSource = _cache.QueryRecent(HistorySearchBox.Text, 80);
    }

    private void OnHistorySearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_historyOpen) ReloadHistoryList();
    }

    private void OnHistorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryEntry entry) return;

        if (entry.SourceKind == TranslationSourceKind.Image)
        {
            SourceTextBox.Visibility = Visibility.Collapsed;
            SourceHeaderLabel.Text = "历史截图记录";
            var safeThumb = _cache.ResolveSafeThumbnailPath(entry.ThumbnailPath);
            if (!string.IsNullOrEmpty(safeThumb) && File.Exists(safeThumb))
            {
                SourceImagePreview.Visibility = Visibility.Visible;
                SourceImagePreview.Source = LoadBitmapImage(File.ReadAllBytes(safeThumb));
            }
            else
            {
                SourceImagePreview.Visibility = Visibility.Collapsed;
            }
            _lastRequest = null;
        }
        else
        {
            SourceImagePreview.Visibility = Visibility.Collapsed;
            SourceTextBox.Visibility = Visibility.Visible;
            SourceTextBox.Text = entry.SourceText;
            SourceHeaderLabel.Text = BuildTextSourceHint();
            _lastRequest = new TranslationRequest(
                TranslationSourceKind.Text,
                entry.SourceText,
                null,
                entry.TargetLanguage);
        }

        DisplayFinalResult(entry.TranslatedText);
        StatusText.Text = $"🕘 历史记录 · {entry.ModelId} · 查询 {entry.HitCount} 次 · {entry.LastUsedAt.LocalDateTime:MM-dd HH:mm}";
    }

    private void OnDeleteHistoryItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is long id)
        {
            e.Handled = true;
            _cache.DeleteEntry(id);
            ReloadHistoryList();
        }
    }

    private async void OnSourceKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            var txt = SourceTextBox.Text.Trim();
            if (!string.IsNullOrEmpty(txt))
                await TranslateTextAsync(txt, bypassCache: false);
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsRequested?.Invoke();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        HidePopup();
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is not System.Windows.Controls.ComboBox)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HidePopup();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_settings.Current.PinWindow) return;
        if (DateTime.UtcNow < _ignoreDeactivateUntil) return;
        if (ProviderCombo.IsDropDownOpen || ModelCombo.IsDropDownOpen || EffortCombo.IsDropDownOpen || TargetLangCombo.IsDropDownOpen)
            return;

        HidePopup();
    }

    private void PositionWindow(System.Drawing.Point? anchorPhysicalPoint)
    {
        if (!_settings.Current.FollowMouse &&
            _settings.Current.WindowLeft.HasValue &&
            _settings.Current.WindowTop.HasValue)
        {
            var savedLeft = _settings.Current.WindowLeft.Value;
            var savedTop = _settings.Current.WindowTop.Value;
            // Guard against disconnected secondary monitors leaving the saved window off-screen
            if (IsDipPointOnAnyMonitor(savedLeft + 40, savedTop + 40))
            {
                Left = savedLeft;
                Top = savedTop;
                return;
            }
        }

        var pt = anchorPhysicalPoint ?? GetCursorPhysicalPos();
        var screen = WinForms.Screen.FromPoint(pt);
        var wa = screen.WorkingArea;

        var (targetScaleX, targetScaleY) = GetMonitorDpiScale(pt);
        var physWidth = (int)Math.Round(Width * targetScaleX);
        var physHeight = (int)Math.Round(Height * targetScaleY);
        var margin = (int)Math.Round(12 * targetScaleX);

        var physX = pt.X + margin;
        var physY = pt.Y + margin;

        if (physX + physWidth > wa.Right) physX = wa.Right - physWidth - 8;
        if (physY + physHeight > wa.Bottom) physY = pt.Y - physHeight - margin;
        if (physX < wa.Left) physX = wa.Left + 8;
        if (physY < wa.Top) physY = wa.Top + 8;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            // Move directly in physical pixels so cross-DPI monitors (e.g. 4K + 1080p) trigger clean WM_DPICHANGED with zero offset
            SetWindowPos(hwnd, new IntPtr(-1), physX, physY, 0, 0, SwpNoSize | SwpNoActivate);
        }
        else
        {
            Left = physX / targetScaleX;
            Top = physY / targetScaleY;
        }
    }

    private bool IsDipPointOnAnyMonitor(double dipX, double dipY)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var px = (int)Math.Round(dipX * (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0));
        var py = (int)Math.Round(dipY * (dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0));
        return WinForms.Screen.AllScreens.Any(s => s.WorkingArea.Contains(px, py));
    }

    private (double ScaleX, double ScaleY) GetMonitorDpiScale(System.Drawing.Point physicalPt)
    {
        try
        {
            var hMon = MonitorFromPoint(new POINT { X = physicalPt.X, Y = physicalPt.Y }, MonitorDefaultToNearest);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MdtEffectiveDpi, out var dpiX, out var dpiY) == 0 && dpiX > 0 && dpiY > 0)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch
        {
            // Fallback to WPF visual DPI on older systems
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        return (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0, dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0);
    }

    private static BitmapImage LoadBitmapImage(byte[] bytes)
    {
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static System.Drawing.Point GetCursorPhysicalPos()
    {
        GetCursorPos(out var pt);
        return new System.Drawing.Point(pt.X, pt.Y);
    }

    private void ApplyNativeWin11Chrome()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int darkMode = 1;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkMode, sizeof(int));

            int cornerPref = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPref, sizeof(int));

            // COLORREF is 0x00BBGGRR for #2D374B
            int borderColor = 0x004B372D;
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
        }
        catch
        {
            // Graceful fallback on older Windows builds
        }
    }

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }
}
