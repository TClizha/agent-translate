using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using AgyTranslate.Models;
using AgyTranslate.Services;
using Xunit;

namespace TranslateApp.Tests;

public sealed class CoreServicesTests
{
    [Fact]
    public void HotkeyParser_ParsesValidAndRejectsInvalid()
    {
        Assert.True(GlobalHotkeyService.TryParseHotkey("Alt+Q", out var mod1, out var vk1));
        Assert.NotEqual(0u, mod1);
        Assert.NotEqual(0u, vk1);

        Assert.True(GlobalHotkeyService.TryParseHotkey("Ctrl+Shift+T", out _, out _));
        Assert.True(GlobalHotkeyService.TryParseHotkey("F8", out var singleMod, out var f8Vk));
        Assert.Equal(0u, singleMod);
        Assert.NotEqual(0u, f8Vk);
        Assert.True(GlobalHotkeyService.TryParseHotkey("Insert", out _, out _));
        Assert.True(GlobalHotkeyService.TryParseHotkey("PrintScreen", out _, out _));
        Assert.True(GlobalHotkeyService.TryParseHotkey("ScrollLock", out _, out _));
        Assert.True(GlobalHotkeyService.TryParseHotkey("Pause", out _, out _));
        Assert.False(GlobalHotkeyService.TryParseHotkey("Q", out _, out _));
        Assert.False(GlobalHotkeyService.TryParseHotkey("", out _, out _));
    }

    [Fact]
    public void SecurityGuards_RejectInjectionAndPathTraversal()
    {
        // Agent name validation (B3)
        Assert.True(AntigravityAcpEngine.IsValidAgentName("translator"));
        Assert.True(AntigravityAcpEngine.IsValidAgentName("my_agent-01"));
        Assert.False(AntigravityAcpEngine.IsValidAgentName(""));
        Assert.False(AntigravityAcpEngine.IsValidAgentName("translator\" & calc.exe"));
        Assert.False(AntigravityAcpEngine.IsValidAgentName("a b"));
        Assert.False(AntigravityAcpEngine.IsValidAgentName("../evil"));

        // Safe thumbnail path containment (B4)
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_sec_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var cache = new HistoryCacheService(
                Path.Combine(tempDir, "history.db"),
                Path.Combine(tempDir, "thumbs"));

            var validThumb = "img_" + new string('a', 64) + ".png";
            Assert.NotNull(cache.ResolveSafeThumbnailPath(validThumb));
            Assert.Null(cache.ResolveSafeThumbnailPath("img_abc123.png"));
            Assert.Null(cache.ResolveSafeThumbnailPath("arbitrary.png"));
            Assert.Null(cache.ResolveSafeThumbnailPath(@"C:\Windows\System32\calc.exe"));
            Assert.Null(cache.ResolveSafeThumbnailPath(@"..\outside.png"));
            Assert.Null(cache.ResolveSafeThumbnailPath(@"\\server\share\x.png"));
            Assert.Null(cache.ResolveSafeThumbnailPath(@"sub/a.png"));
            Assert.Null(cache.ResolveSafeThumbnailPath(@"evil.exe"));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void StartupService_TracksExecutablePathOwnershipCleanly()
    {
        var testName = "AgentTranslate_Test_" + Guid.NewGuid().ToString("N");
        const string exeA = @"C:\Test Path\Installed\AgentTranslate.exe";
        const string exeB = @"D:\Portable\AgentTranslate.exe";
        try
        {
            Assert.False(StartupService.IsEnabled(exeA, testName));

            var (okOn, errOn) = StartupService.SetEnabled(true, exeA, testName);
            Assert.True(okOn, errOn);
            Assert.True(StartupService.IsEnabled(exeA, testName));
            Assert.False(StartupService.IsEnabled(exeB, testName));

            // Disabling from exeB must NOT wipe exeA's startup entry
            var (okOffB, errOffB) = StartupService.SetEnabled(false, exeB, testName);
            Assert.True(okOffB, errOffB);
            Assert.True(StartupService.IsEnabled(exeA, testName));

            // Disabling from exeA removes it cleanly
            var (okOffA, errOffA) = StartupService.SetEnabled(false, exeA, testName);
            Assert.True(okOffA, errOffA);
            Assert.False(StartupService.IsEnabled(exeA, testName));
        }
        finally
        {
            StartupService.SetEnabled(false, exeA, testName);
        }
    }

    [Fact]
    public void MathMarkdownRenderer_RendersInlineAndBlockLatexSafely()
    {
        Assert.True(MathMarkdownRenderer.ContainsMathOrRichMarkdown("电容 $C_{r,LV}$ 两端电压"));
        Assert.False(MathMarkdownRenderer.ContainsMathOrRichMarkdown("普通中文译文"));
        Assert.False(MathMarkdownRenderer.ContainsMathOrRichMarkdown("It costs $10 to $20 per month."));

        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var doc = MathMarkdownRenderer.Render(
                    "在死区时间 $t_d$ 内，励磁电流 $i_m$ 可假定为恒定，且等于其峰值 $I_m$。\n\n" +
                    "$$C_{r,HV(LV)}=\\frac{1}{4\\pi^2L_{r,HV(LV)}f_r^2}\\tag{2.5}$$\n\n" +
                    "$$\\begin{aligned} a &= b + c \\\\ d &= \\dfrac{e}{f} \\end{aligned}$$\n\n" +
                    "异常未闭合 $v_{broken");
                Assert.True(doc.Blocks.Count >= 4);
                var firstPara = Assert.IsType<System.Windows.Documents.Paragraph>(doc.Blocks.FirstBlock);
                Assert.Contains(firstPara.Inlines, inline => inline is System.Windows.Documents.InlineUIContainer);
                Assert.Equal(2, doc.Blocks.OfType<System.Windows.Documents.BlockUIContainer>().Count());

                // Verify display fraction renders at full readable height (>= 32px), not tiny 14px
                var firstBlockContainer = doc.Blocks.OfType<System.Windows.Documents.BlockUIContainer>().First();
                var card = Assert.IsType<System.Windows.Controls.Border>(firstBlockContainer.Child);
                var grid = Assert.IsType<System.Windows.Controls.Grid>(card.Child);
                var scroller = Assert.IsType<System.Windows.Controls.ScrollViewer>(grid.Children[0]);
                var host = Assert.IsType<System.Windows.Controls.ContentControl>(scroller.Content);
                var img = Assert.IsType<System.Windows.Controls.Image>(host.Content);
                Assert.True(img.Height >= 32, $"Expected full-size display fraction (>=32px), got {img.Height:F1}px");
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(staEx);
    }

    [Fact]
    public async Task EngineCoordinator_WarmPoolSwrRefreshAndIdleLifecycle()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_pool_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new SettingsService(tempDir);
            settings.Current.SessionIdleResetMinutes = 5;
            settings.Current.InactiveEngineIdleDisposeMinutes = 15;

            using var cache = new HistoryCacheService(
                Path.Combine(tempDir, "history.db"),
                Path.Combine(tempDir, "thumbs"));

            var fakes = new Dictionary<ProviderKind, FakeEngine>();
            await using var coordinator = new EngineCoordinator(settings, cache, kind =>
            {
                var fake = new FakeEngine(kind);
                fakes[kind] = fake;
                return fake;
            });

            await coordinator.EnsureConnectedAsync(ProviderKind.Antigravity);
            await coordinator.TranslateAsync(
                new TranslationRequest(TranslationSourceKind.Text, "Hello pool", null, "Simplified Chinese"),
                _ => { });
            Assert.Equal(1, fakes[ProviderKind.Antigravity].ConnectCount);
            Assert.True(fakes[ProviderKind.Antigravity].HasConversationHistory);

            await coordinator.EnsureConnectedAsync(ProviderKind.Codex, backgroundRefreshIfWarm: true);
            Assert.True(coordinator.IsInWarmPool(ProviderKind.Antigravity));
            Assert.True(coordinator.IsInWarmPool(ProviderKind.Codex));
            Assert.False(fakes[ProviderKind.Antigravity].Disposed);

            await coordinator.EnsureConnectedAsync(ProviderKind.Antigravity, backgroundRefreshIfWarm: true);
            Assert.Equal(1, fakes[ProviderKind.Antigravity].ConnectCount);
            await Task.Delay(80);
            Assert.True(fakes[ProviderKind.Antigravity].RefreshCount >= 1);

            await coordinator.RunMaintenanceTickAsync(DateTimeOffset.UtcNow.AddMinutes(6));
            Assert.Equal(1, fakes[ProviderKind.Antigravity].ResetCount);
            Assert.False(fakes[ProviderKind.Antigravity].HasConversationHistory);
            Assert.False(fakes[ProviderKind.Codex].Disposed);

            await coordinator.RunMaintenanceTickAsync(DateTimeOffset.UtcNow.AddMinutes(16));
            Assert.True(fakes[ProviderKind.Codex].Disposed);
            Assert.False(coordinator.IsInWarmPool(ProviderKind.Codex));
            Assert.True(coordinator.IsInWarmPool(ProviderKind.Antigravity));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void AppSettings_PopupTemporarySelectionDoesNotOverwriteSavedDefaults()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_defaults_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc1 = new SettingsService(tempDir);
            svc1.Current.DefaultProvider = ProviderKind.Antigravity;
            svc1.Current.SetDefaultModel(ProviderKind.Antigravity, "gemini-4-hydrogen");
            svc1.Current.SetDefaultEffort(ProviderKind.Antigravity, "low");
            svc1.Current.SetDefaultModel(ProviderKind.Codex, "gpt-6-luna");
            svc1.Current.SetDefaultEffort(ProviderKind.Codex, "low");
            svc1.Save();

            svc1.Current.ActiveProvider = ProviderKind.Codex;
            svc1.Current.SetSelectedModel(ProviderKind.Antigravity, "gemini-4-neon");
            svc1.Current.SetSelectedEffort(ProviderKind.Antigravity, "xhigh");
            svc1.Save();

            var svc2 = new SettingsService(tempDir);
            Assert.Equal(ProviderKind.Antigravity, svc2.Current.ActiveProvider);
            Assert.Equal(ProviderKind.Antigravity, svc2.Current.DefaultProvider);
            Assert.Equal("gemini-4-hydrogen", svc2.Current.GetSelectedModel(ProviderKind.Antigravity));
            Assert.Equal("low", svc2.Current.GetSelectedEffort(ProviderKind.Antigravity));
            Assert.Equal("gpt-6-luna", svc2.Current.GetSelectedModel(ProviderKind.Codex));
            Assert.Equal("low", svc2.Current.GetSelectedEffort(ProviderKind.Codex));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void HistoryCache_DeduplicatesNormalizedTextAndExpiresProperly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var cache = new HistoryCacheService(
                Path.Combine(tempDir, "history.db"),
                Path.Combine(tempDir, "thumbs"));

            var h1 = HistoryCacheService.ComputeTextHash("  Hello   world! \r\n");
            var h2 = HistoryCacheService.ComputeTextHash("Hello world!");
            Assert.Equal(h1, h2);

            cache.Upsert(h1, TranslationSourceKind.Text, "Hello world!", null, "Simplified Chinese", "你好，世界！", ProviderKind.Antigravity, "gemini-4-hydrogen", "low");

            var hit = cache.TryGetFresh(h2, "Simplified Chinese", retentionDays: 30);
            Assert.NotNull(hit);
            Assert.Equal("你好，世界！", hit!.TranslatedText);
            Assert.Equal(2, hit.HitCount);

            var recent = cache.QueryRecent("世界");
            Assert.Single(recent);
            Assert.Equal(1, cache.GetTotalCount());

            cache.ClearAll();
            Assert.Equal(0, cache.GetTotalCount());
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task EngineCoordinator_LiveAntigravityAcp_TextCacheAndImage()
    {
        // Live CLI test is opt-in only so plain `dotnet test` never sends network LLM requests
        if (!string.Equals(Environment.GetEnvironmentVariable("AGENT_TRANSLATE_RUN_LIVE_TESTS"), "1", StringComparison.Ordinal))
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_live_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new SettingsService(tempDir);
            settings.Current.DefaultProvider = ProviderKind.Antigravity;
            settings.Current.ActiveProvider = ProviderKind.Antigravity;
            settings.Current.SetDefaultModel(ProviderKind.Antigravity, "gemini-4-hydrogen");
            settings.Current.SetDefaultEffort(ProviderKind.Antigravity, "low");

            if (settings.ResolveAgyBinary() == null)
                return;

            using var cache = new HistoryCacheService(
                Path.Combine(tempDir, "history.db"),
                Path.Combine(tempDir, "thumbs"));

            await using var coordinator = new EngineCoordinator(settings, cache);

            var catalog = await coordinator.EnsureConnectedAsync(ProviderKind.Antigravity);
            Assert.NotEmpty(catalog.Models);
            Assert.Contains(catalog.Models, m => m.Id == "gemini-4-hydrogen");

            var chunks = new List<string>();
            var r1 = await coordinator.TranslateAsync(
                new TranslationRequest(TranslationSourceKind.Text, "Deterministic caching prevents duplicate LLM calls.", null, "Simplified Chinese"),
                delta => chunks.Add(delta));

            Assert.False(r1.FromCache);
            Assert.False(string.IsNullOrWhiteSpace(r1.TranslatedText));
            Assert.NotEmpty(chunks);

            var r2 = await coordinator.TranslateAsync(
                new TranslationRequest(TranslationSourceKind.Text, "  Deterministic   caching prevents duplicate LLM calls.  ", null, "Simplified Chinese"),
                _ => { });

            Assert.True(r2.FromCache);
            Assert.Equal(r1.TranslatedText, r2.TranslatedText);
            Assert.True(r2.ElapsedMs < 100, $"Expected fast cache hit, got {r2.ElapsedMs}ms");

            // Generate synthetic in-memory PNG test image
            byte[] imgBytes;
            using (var bmp = new Bitmap(420, 90))
            using (var g = Graphics.FromImage(bmp))
            using (var font = new Font("Arial", 20, FontStyle.Bold))
            using (var ms = new MemoryStream())
            {
                g.Clear(Color.White);
                g.DrawString("Fast multimodal ACP test.", font, Brushes.Black, 15, 25);
                bmp.Save(ms, ImageFormat.Png);
                imgBytes = ms.ToArray();
            }

            var rImg = await coordinator.TranslateAsync(
                new TranslationRequest(TranslationSourceKind.Image, null, imgBytes, "Simplified Chinese"),
                _ => { });

            Assert.False(rImg.FromCache);
            Assert.False(string.IsNullOrWhiteSpace(rImg.TranslatedText));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class FakeEngine(ProviderKind kind) : ITranslationEngine
    {
        public ProviderKind Kind { get; } = kind;
        public bool IsConnected { get; private set; }
        public bool HasConversationHistory { get; private set; }
        public ModelCatalog? Catalog { get; private set; }
        public int ConnectCount { get; private set; }
        public int RefreshCount { get; private set; }
        public int ResetCount { get; private set; }
        public bool Disposed { get; private set; }

        public Task<ModelCatalog> ConnectAsync(CancellationToken ct = default)
        {
            ConnectCount++;
            IsConnected = true;
            Catalog = new ModelCatalog(
                Kind,
                [new ModelOption($"{Kind}-m1", $"{Kind} Model 1", ["low", "high"], "low")],
                ["low", "high"],
                $"{Kind}-m1",
                "low");
            return Task.FromResult(Catalog);
        }

        public Task<ModelCatalog> RefreshModelsAsync(CancellationToken ct = default)
        {
            RefreshCount++;
            Catalog = new ModelCatalog(
                Kind,
                [
                    new ModelOption($"{Kind}-m1", $"{Kind} Model 1", ["low", "high"], "low"),
                    new ModelOption($"{Kind}-m2", $"{Kind} Model 2", ["low", "high"], "low")
                ],
                ["low", "high"],
                $"{Kind}-m1",
                "low");
            return Task.FromResult(Catalog);
        }

        public Task<TranslationResult> TranslateAsync(
            TranslationRequest request,
            string modelId,
            string effort,
            Action<string> onDelta,
            CancellationToken ct = default)
        {
            HasConversationHistory = true;
            onDelta("ok");
            return Task.FromResult(new TranslationResult("ok", Kind, modelId, effort, false, 10, 5, null));
        }

        public Task ResetSessionAsync(CancellationToken ct = default)
        {
            ResetCount++;
            HasConversationHistory = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}
