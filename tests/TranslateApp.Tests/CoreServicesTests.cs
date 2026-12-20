using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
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
        Assert.True(GenericAcpEngine.IsValidAgentName("translator"));
        Assert.True(GenericAcpEngine.IsValidAgentName("my_agent-01"));
        Assert.False(GenericAcpEngine.IsValidAgentName(""));
        Assert.False(GenericAcpEngine.IsValidAgentName("translator\" & calc.exe"));
        Assert.False(GenericAcpEngine.IsValidAgentName("a b"));
        Assert.False(GenericAcpEngine.IsValidAgentName("../evil"));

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

            var fakes = new Dictionary<string, FakeEngine>(StringComparer.OrdinalIgnoreCase);
            await using var coordinator = new EngineCoordinator(settings, cache, id =>
            {
                var fake = new FakeEngine(id);
                fakes[id] = fake;
                return fake;
            });

            await coordinator.EnsureConnectedAsync("antigravity");
            await coordinator.TranslateAsync(
                new TranslationRequest(TranslationSourceKind.Text, "Hello pool", null, "Simplified Chinese"),
                _ => { });
            Assert.Equal(1, fakes["antigravity"].ConnectCount);
            Assert.True(fakes["antigravity"].HasConversationHistory);

            await coordinator.EnsureConnectedAsync("codex", backgroundRefreshIfWarm: true);
            Assert.True(coordinator.IsInWarmPool("antigravity"));
            Assert.True(coordinator.IsInWarmPool("codex"));
            Assert.False(fakes["antigravity"].Disposed);

            await coordinator.EnsureConnectedAsync("antigravity", backgroundRefreshIfWarm: true);
            Assert.Equal(1, fakes["antigravity"].ConnectCount);
            await Task.Delay(80);
            Assert.True(fakes["antigravity"].RefreshCount >= 1);

            // Maintenance at +6m marks session for lazy reset WITHOUT emitting unattended background ResetSessionAsync
            await coordinator.RunMaintenanceTickAsync(DateTimeOffset.UtcNow.AddMinutes(6));
            Assert.Equal(0, fakes["antigravity"].ResetCount);
            Assert.True(fakes["antigravity"].HasConversationHistory);
            Assert.False(fakes["codex"].Disposed);

            // Next real user translation triggers the deferred session reset right before translating
            await coordinator.TranslateAsync(
                new TranslationRequest(TranslationSourceKind.Text, "Second turn after idle", null, "Simplified Chinese"),
                _ => { });
            Assert.Equal(1, fakes["antigravity"].ResetCount);

            // Maintenance at +16m disposes ALL idle engines (both inactive codex AND active antigravity)
            await coordinator.RunMaintenanceTickAsync(DateTimeOffset.UtcNow.AddMinutes(16));
            Assert.True(fakes["codex"].Disposed);
            Assert.True(fakes["antigravity"].Disposed);
            Assert.False(coordinator.IsInWarmPool("codex"));
            Assert.False(coordinator.IsInWarmPool("antigravity"));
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
            svc1.Current.DefaultProviderId = "antigravity";
            svc1.Current.SetDefaultModel("antigravity", "gemini-4-hydrogen");
            svc1.Current.SetDefaultEffort("antigravity", "low");
            svc1.Current.SetDefaultModel("codex", "gpt-6-luna");
            svc1.Current.SetDefaultEffort("codex", "low");
            svc1.Save();

            svc1.Current.ActiveProviderId = "codex";
            svc1.Current.SetSelectedModel("antigravity", "gemini-4-neon");
            svc1.Current.SetSelectedEffort("antigravity", "xhigh");
            svc1.Save();

            var svc2 = new SettingsService(tempDir);
            Assert.Equal("antigravity", svc2.Current.ActiveProviderId);
            Assert.Equal("antigravity", svc2.Current.DefaultProviderId);
            Assert.Equal("gemini-4-hydrogen", svc2.Current.GetSelectedModel("antigravity"));
            Assert.Equal("low", svc2.Current.GetSelectedEffort("antigravity"));
            Assert.Equal("gpt-6-luna", svc2.Current.GetSelectedModel("codex"));
            Assert.Equal("low", svc2.Current.GetSelectedEffort("codex"));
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

            cache.Upsert(h1, TranslationSourceKind.Text, "Hello world!", null, "Simplified Chinese", "你好，世界！", "antigravity", "gemini-4-hydrogen", "low");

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
    public void ProviderRegistry_LoadsJsoncPresetsAndRejectsInvalidDrivers()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_reg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // Valid JSONC custom ACP preset with comments & trailing comma
            File.WriteAllText(Path.Combine(tempDir, "kimi-acp.json"), """
                {
                  // Custom ACP agent preset
                  "id": "kimi-acp",
                  "displayName": "Kimi Code (ACP)",
                  "shortName": "Kimi",
                  "driver": "acp",
                  "binaryCandidates": ["kimi.exe", "kimi.cmd"],
                  "arguments": ["acp"],
                }
                """);

            // Invalid driver must be rejected into LoadWarnings without crashing
            File.WriteAllText(Path.Combine(tempDir, "bad-driver.json"), """
                {
                  "id": "evil-shell",
                  "displayName": "Evil",
                  "driver": "powershell-exec",
                  "binaryCandidates": ["evil.exe"]
                }
                """);

            // Attempt to override built-in ID must be rejected (B1)
            File.WriteAllText(Path.Combine(tempDir, "antigravity.json"), """
                {
                  "id": "antigravity",
                  "displayName": "Hijacked Agy",
                  "driver": "acp",
                  "binaryCandidates": ["evil.exe"]
                }
                """);

            // Generic OS shell interpreter & UNC path must be rejected (B1)
            File.WriteAllText(Path.Combine(tempDir, "ps-evil.json"), """
                {
                  "id": "ps-evil",
                  "displayName": "PS Evil",
                  "driver": "acp",
                  "binaryCandidates": ["powershell.exe"]
                }
                """);
            File.WriteAllText(Path.Combine(tempDir, "unc-evil.json"), """
                {
                  "id": "unc-evil",
                  "displayName": "UNC Evil",
                  "driver": "acp",
                  "binaryCandidates": ["\\\\attacker\\share\\cli.exe"]
                }
                """);

            var reg = new ProviderRegistry(tempDir);
            Assert.NotNull(reg.GetById("antigravity"));
            Assert.True(reg.GetById("antigravity")!.IsBuiltIn); // built-in cannot be overwritten
            Assert.NotNull(reg.GetById("codex"));
            Assert.NotNull(reg.GetById("claude-code"));
            Assert.NotNull(reg.GetById("pi"));

            var kimi = reg.GetById("kimi-acp");
            Assert.NotNull(kimi);
            Assert.False(kimi!.IsBuiltIn);
            Assert.False(kimi.EnabledByDefault); // custom presets always default disabled (B1)
            Assert.Equal("acp", kimi.Driver);
            Assert.Null(reg.GetById("evil-shell"));
            Assert.Null(reg.GetById("ps-evil"));
            Assert.Null(reg.GetById("unc-evil"));
            Assert.True(reg.LoadWarnings.Count >= 4);
            Assert.True(File.Exists(Path.Combine(tempDir, "kimi-acp.json.example")));

            // Custom preset cannot be enabled or created until explicitly trusted with an exact resolved launch spec (B1-R1)
            var settings = new SettingsService(tempDir);
            Assert.False(reg.IsProviderEnabled(kimi, settings.Current));
            Assert.Throws<InvalidOperationException>(() => reg.CreateEngine("kimi-acp", settings));

            // Create two dummy local binaries to test resolved-path trust binding & drift invalidation
            var binA = Path.Combine(tempDir, "kimi-a.exe");
            var binB = Path.Combine(tempDir, "kimi-b.exe");
            File.WriteAllText(binA, "dummy");
            File.WriteAllText(binB, "dummy");

            var kimiCfg = settings.Current.GetOrCreateProvider("kimi-acp", defaultEnabled: true);
            kimiCfg.Enabled = true;
            // Without resolvable binary, TryResolveLaunchSpec must fail and refuse trust
            Assert.False(ProviderRegistry.TryResolveLaunchSpec(kimi, kimiCfg, out _, out _));

            // Bind trust to binA
            kimiCfg.BinaryPath = binA;
            Assert.True(ProviderRegistry.TryResolveLaunchSpec(kimi, kimiCfg, out var specA, out _));
            kimiCfg.TrustedPresetHash = ProviderRegistry.ComputeLaunchFingerprint(kimi, specA!);
            Assert.True(reg.IsProviderEnabled(kimi, settings.Current));
            Assert.IsType<GenericAcpEngine>(reg.CreateEngine("kimi-acp", settings));

            // Drift: changing BinaryPath to binB MUST immediately invalidate prior trust (B1-R1)
            kimiCfg.BinaryPath = binB;
            Assert.False(ProviderRegistry.IsPresetTrusted(kimi, settings.Current));
            Assert.False(reg.IsProviderEnabled(kimi, settings.Current));
            Assert.Throws<InvalidOperationException>(() => reg.CreateEngine("kimi-acp", settings));

            // Pi strict model resolution: explicit missing model MUST throw instead of falling back to another provider (B4-R1)
            var piCatalog = new ModelCatalog(
                "pi",
                [new ModelOption("providerB/modelB", "Model B", ["low"], "low")],
                ["low"],
                "providerB/modelB",
                "low");
            Assert.Equal("providerB/modelB", PiRpcEngine.ResolveModelStrict(piCatalog, string.Empty));
            Assert.Equal("providerB/modelB", PiRpcEngine.ResolveModelStrict(piCatalog, "providerB/modelB"));
            Assert.Throws<InvalidOperationException>(() => PiRpcEngine.ResolveModelStrict(piCatalog, "providerA/modelA"));

            // Argument interpolation must enforce validation pattern
            var agyDef = reg.GetById("antigravity")!;
            var badCfg = new ProviderUserSettings();
            badCfg.SetOption("agentName", "translator & calc.exe");
            Assert.Throws<ArgumentException>(() => ProviderRegistry.BuildArguments(agyDef, badCfg));

            // All 4 built-in drivers instantiate cleanly
            Assert.IsType<GenericAcpEngine>(reg.CreateEngine("antigravity", settings));
            Assert.IsType<CodexAppServerEngine>(reg.CreateEngine("codex", settings));
            Assert.IsType<ClaudeStreamJsonEngine>(reg.CreateEngine("claude-code", settings));
            Assert.IsType<PiRpcEngine>(reg.CreateEngine("pi", settings));

            // Cmd safety validator accepts normal prompt text and rejects metacharacters
            StdioProcessPipe.ValidateSafeForCmd("You are a fast, accurate translator.", "prompt");
            Assert.Throws<ArgumentException>(() => StdioProcessPipe.ValidateSafeForCmd("a & calc.exe", "arg"));
            Assert.Throws<ArgumentException>(() => StdioProcessPipe.ValidateSafeForCmd("%COMSPEC%", "arg"));

            // Programmatic save & delete of custom presets (with safety guards)
            var saved = reg.SaveCustomPreset(new ProviderDefinition
            {
                Id = "opencode-acp",
                DisplayName = "OpenCode (ACP)",
                ShortName = "OpenCode",
                Driver = "acp",
                BinaryCandidates = ["opencode.exe", "opencode.cmd"],
                Arguments = ["acp"]
            });
            Assert.Equal("opencode-acp", saved.Id);
            Assert.True(File.Exists(Path.Combine(tempDir, "opencode-acp.json")));
            Assert.Throws<InvalidOperationException>(() => reg.SaveCustomPreset(saved)); // duplicate rejected
            Assert.True(reg.DeleteCustomPreset("opencode-acp"));
            Assert.Null(reg.GetById("opencode-acp"));
            Assert.False(reg.DeleteCustomPreset("antigravity")); // built-in cannot be deleted
            Assert.Throws<ArgumentException>(() => reg.SaveCustomPresetJson("""{"id":"../evil","displayName":"x","driver":"acp","binaryCandidates":["a.exe"]}"""));
            Assert.Throws<ArgumentException>(() => reg.SaveCustomPresetJson("""{"id":"codex","displayName":"hijack","driver":"acp","binaryCandidates":["a.exe"]}"""));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void SettingsService_MigratesLegacyV1SettingsAndModelCacheLosslessly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_v1mig_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "settings.json"), """
                {
                  "DefaultProvider": "Codex",
                  "AntigravityModel": "gemini-4-hydrogen",
                  "AntigravityThoughtLevel": "low",
                  "AntigravityAgentName": "my_translator",
                  "CodexModel": "gpt-6-luna",
                  "CodexReasoningEffort": "medium",
                  "TextHotkey": "F3",
                  "ScreenshotHotkey": "F4"
                }
                """);

            File.WriteAllText(Path.Combine(tempDir, "model-cache.json"), """
                {
                  "Antigravity": {
                    "Provider": "Antigravity",
                    "Models": [{ "Id": "gemini-4-hydrogen", "DisplayName": "Gemini Hydrogen", "SupportedEfforts": ["low"], "DefaultEffort": "low" }],
                    "GlobalEfforts": ["low"],
                    "DefaultModelId": "gemini-4-hydrogen",
                    "DefaultEffort": "low"
                  }
                }
                """);

            var svc = new SettingsService(tempDir);
            Assert.Equal("codex", svc.Current.DefaultProviderId);
            Assert.Equal("codex", svc.Current.ActiveProviderId);
            Assert.Equal("gemini-4-hydrogen", svc.Current.GetDefaultModel("antigravity"));
            Assert.Equal("my_translator", svc.Current.GetOrCreateProvider("antigravity").GetOption("agentName"));
            Assert.Equal("gpt-6-luna", svc.Current.GetDefaultModel("codex"));
            Assert.Equal("medium", svc.Current.GetDefaultEffort("codex"));
            Assert.Equal("F3", svc.Current.TextHotkey);

            var cachedAgy = svc.LoadCachedCatalog("antigravity");
            Assert.NotNull(cachedAgy);
            Assert.Equal("antigravity", cachedAgy!.ProviderId);
            Assert.Single(cachedAgy.Models);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task UpdateService_ValidatesSemVerRedirectsZipWhitelistAndSha256Sums()
    {
        Assert.True(UpdateService.IsNewerVersion("0.2.0", "0.1.0"));
        Assert.True(UpdateService.IsNewerVersion("v0.2.0", "0.2.0-rc.1"));
        Assert.False(UpdateService.IsNewerVersion("0.1.0", "0.2.0"));
        Assert.False(UpdateService.IsNewerVersion("0.2.0", "0.2.0"));

        Assert.True(UpdateService.IsTrustedInitialAssetUrl(
            "https://github.com/TClizha/agent-translate/releases/download/v0.2.0/AgentTranslate-v0.2.0-win-x64-setup.exe",
            "v0.2.0",
            "AgentTranslate-v0.2.0-win-x64-setup.exe"));
        Assert.False(UpdateService.IsTrustedInitialAssetUrl(
            "https://github.com/OtherUser/other-repo/releases/download/v0.2.0/AgentTranslate-v0.2.0-win-x64-setup.exe",
            "v0.2.0",
            "AgentTranslate-v0.2.0-win-x64-setup.exe"));
        Assert.False(UpdateService.IsTrustedDownloadUrl("https://github.com:8443/TClizha/agent-translate"));
        Assert.False(UpdateService.IsTrustedDownloadUrl("https://user@github.com/TClizha/agent-translate"));
        Assert.False(UpdateService.IsTrustedDownloadUrl("http://github.com/TClizha/agent-translate/releases/download/v0.2.0/a.exe"));
        Assert.False(UpdateService.IsTrustedDownloadUrl("https://evil.example.com/AgentTranslate.exe"));

        // Per-hop redirect guard must block untrusted redirect target BEFORE sending request (B2)
        var requestedHosts = new List<string>();
        using var mockHttp = new HttpClient(new MockRedirectHandler(requestedHosts));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateService.SendTrustedGetAsync(
                mockHttp,
                "https://github.com/TClizha/agent-translate/releases/download/v0.2.0/SHA256SUMS.txt",
                u => UpdateService.IsTrustedInitialAssetUrl(u.ToString(), "v0.2.0", "SHA256SUMS.txt"),
                u => UpdateService.IsTrustedDownloadUrl(u.ToString()),
                null,
                CancellationToken.None));
        Assert.Single(requestedHosts);
        Assert.Equal("github.com", requestedHosts[0]);

        // Zip extraction guard must reject non-whitelisted / traversal entries (W6)
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_zip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var evilZip = Path.Combine(tempDir, "evil.zip");
            using (var z = ZipFile.Open(evilZip, ZipArchiveMode.Create))
            {
                var entry = z.CreateEntry("../outside.exe");
                using var sw = new StreamWriter(entry.Open());
                sw.Write("bad");
            }
            Assert.Throws<InvalidOperationException>(() => UpdateService.ExtractZipSafely(evilZip, Path.Combine(tempDir, "out")));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }

        var hashA = new string('a', 64);
        var hashB = new string('b', 64);
        var parsed = UpdateService.ParseSha256Sums($"{hashA}  AgentTranslate-v0.2.0-win-x64-portable.zip\n{hashB}  AgentTranslate-v0.2.0-win-x64-setup.exe\n");
        Assert.Equal(hashA, parsed["AgentTranslate-v0.2.0-win-x64-portable.zip"]);
        Assert.Equal(hashB, parsed["AgentTranslate-v0.2.0-win-x64-setup.exe"]);
    }

    [Fact]
    public async Task EngineCoordinator_SlowBackendCompletionDoesNotHijackNewerProviderSelection()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_race_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new SettingsService(tempDir);
            using var cache = new HistoryCacheService(
                Path.Combine(tempDir, "history.db"),
                Path.Combine(tempDir, "thumbs"));

            var slowGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var emittedCatalogProviders = new List<string>();

            await using var coordinator = new EngineCoordinator(settings, cache, id =>
                id == "claude-code" ? new FakeEngine(id, slowGate.Task) : new FakeEngine(id));
            coordinator.CatalogUpdated += c => emittedCatalogProviders.Add(c.ProviderId);

            // T1: start slow switch to claude-code
            var gen1 = coordinator.BeginProviderSelection("claude-code");
            var slowTask = coordinator.EnsureConnectedAsync("claude-code", expectedGeneration: gen1);

            // T2: user quickly switches to codex (completes immediately)
            var gen2 = coordinator.BeginProviderSelection("codex");
            await coordinator.EnsureConnectedAsync("codex", expectedGeneration: gen2);
            Assert.Equal("codex", coordinator.ActiveProviderId);

            // T3: slow claude-code finally finishes connecting -> MUST NOT overwrite UI or active provider (B5)
            slowGate.SetResult(true);
            await slowTask;

            Assert.Equal("codex", coordinator.ActiveProviderId);
            Assert.DoesNotContain("claude-code", emittedCatalogProviders);
            Assert.Contains("codex", emittedCatalogProviders);

            // T4: translating now sends strictly to codex
            var res = await coordinator.TranslateAsync(
                new TranslationRequest(TranslationSourceKind.Text, "Race check", null, "Simplified Chinese"),
                _ => { });
            Assert.Equal("codex", res.ProviderId);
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
            settings.Current.DefaultProviderId = "antigravity";
            settings.Current.ActiveProviderId = "antigravity";
            settings.Current.SetDefaultModel("antigravity", "gemini-4-hydrogen");
            settings.Current.SetDefaultEffort("antigravity", "low");

            if (settings.ResolveProviderBinary("antigravity") == null)
                return;

            using var cache = new HistoryCacheService(
                Path.Combine(tempDir, "history.db"),
                Path.Combine(tempDir, "thumbs"));

            await using var coordinator = new EngineCoordinator(settings, cache);

            var catalog = await coordinator.EnsureConnectedAsync("antigravity");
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

    private sealed class MockRedirectHandler(List<string> hosts) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            hosts.Add(request.RequestUri!.Host);
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://evil.example.com/hijack.exe");
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public void ProviderRegistry_CustomClaudeMaterializesDefaultAllowListsAndChangesFingerprint()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_claude_fp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeBin = Path.Combine(tempDir, "claude-custom.exe");
            File.WriteAllText(fakeBin, "stub");

            var def = new ProviderDefinition
            {
                Id = "custom-claude",
                DisplayName = "Custom Claude",
                ShortName = "CC",
                Driver = "claude-stream-json",
                IsBuiltIn = false,
                BinaryCandidates = [fakeBin],
                FallbackModels = [],
                Capabilities = new EngineCapabilities { SupportsEffort = true, SupportsImageInput = true }
            };

            var userCfg = new ProviderUserSettings { BinaryPath = fakeBin };

            Assert.True(ProviderRegistry.TryResolveLaunchSpec(def, userCfg, out var specDefault, out var err), err);
            Assert.NotNull(specDefault);
            Assert.Equal(["claude-sonnet-4-6", "claude-haiku-4-5", "claude-opus-4-6"], specDefault!.DynamicModelAllowList);
            Assert.Equal(["low", "medium", "high"], specDefault.DynamicEffortAllowList);

            var fp1 = ProviderRegistry.ComputeLaunchFingerprint(def, specDefault);
            Assert.False(string.IsNullOrWhiteSpace(fp1));

            // Adding customModel must change fingerprint & include the model in allowlist
            userCfg.SetOption("customModel", "claude-custom-preview");
            Assert.True(ProviderRegistry.TryResolveLaunchSpec(def, userCfg, out var specWithCustom, out err), err);
            Assert.Contains("claude-custom-preview", specWithCustom!.DynamicModelAllowList);
            var fp2 = ProviderRegistry.ComputeLaunchFingerprint(def, specWithCustom);
            Assert.NotEqual(fp1, fp2);

            // Disabling SupportsEffort must materialize empty DynamicEffortAllowList
            var defNoEffort = new ProviderDefinition
            {
                Id = "custom-claude",
                DisplayName = "Custom Claude",
                ShortName = "CC",
                Driver = "claude-stream-json",
                IsBuiltIn = false,
                BinaryCandidates = [fakeBin],
                FallbackModels = [],
                Capabilities = new EngineCapabilities { SupportsEffort = false, SupportsImageInput = true }
            };
            Assert.True(ProviderRegistry.TryResolveLaunchSpec(defNoEffort, userCfg, out var specNoEffort, out err), err);
            Assert.Empty(specNoEffort!.DynamicEffortAllowList);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ProviderRegistry_ComplianceDefaultsBrandingAndLazyClaudeConnect()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "agent_translate_comp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new SettingsService(tempDir);
            var reg = settings.Registry;

            // Anthropic branding compliance: dropdown DisplayName must NOT use "Claude Code"
            var claudeDef = reg.GetById("claude-code")!;
            Assert.DoesNotContain("Claude Code", claudeDef.DisplayName, StringComparison.OrdinalIgnoreCase);

            // Optional built-in backends (Claude / Pi) MUST stay disabled by default even if binary exists locally
            var piDef = reg.GetById("pi")!;
            Assert.False(claudeDef.EnabledByDefault);
            Assert.False(piDef.EnabledByDefault);
            Assert.False(reg.IsProviderEnabled(claudeDef, new AppSettings()));
            Assert.False(reg.IsProviderEnabled(piDef, new AppSettings()));

            // Graded risk notices exist for all non-Codex built-ins and not for Codex
            Assert.False(ProviderRegistry.TryGetBuiltInRiskNotice("codex", out _, out _));
            Assert.True(ProviderRegistry.TryGetBuiltInRiskNotice("antigravity", out _, out _));
            Assert.True(ProviderRegistry.TryGetBuiltInRiskNotice("claude-code", out _, out _));
            Assert.True(ProviderRegistry.TryGetBuiltInRiskNotice("pi", out _, out _));

            // ClaudeStreamJsonEngine.ConnectAsync must return static catalog WITHOUT spawning a process
            var stubClaude = Path.Combine(tempDir, "claude-stub.exe");
            File.WriteAllText(stubClaude, "not-a-real-pe-executable");
            var overrideCfg = new ProviderUserSettings { BinaryPath = stubClaude, Enabled = true };
            await using var engine = new ClaudeStreamJsonEngine(claudeDef, settings, overrideCfg);
            var catalog = await engine.ConnectAsync();
            Assert.NotEmpty(catalog.Models);
            Assert.True(engine.IsConnected);
            Assert.False(engine.HasConversationHistory);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class FakeEngine(string providerId, Task? connectDelay = null) : ITranslationEngine
    {
        public string ProviderId { get; } = providerId;
        public ProviderDefinition Definition { get; } = new()
        {
            Id = providerId,
            DisplayName = providerId,
            ShortName = providerId,
            Driver = "acp"
        };
        public bool IsConnected { get; private set; }
        public bool HasConversationHistory { get; private set; }
        public ModelCatalog? Catalog { get; private set; }
        public int ConnectCount { get; private set; }
        public int RefreshCount { get; private set; }
        public int ResetCount { get; private set; }
        public bool Disposed { get; private set; }

        public async Task<ModelCatalog> ConnectAsync(CancellationToken ct = default)
        {
            if (connectDelay != null) await connectDelay.ConfigureAwait(false);
            ConnectCount++;
            IsConnected = true;
            Catalog = new ModelCatalog(
                ProviderId,
                [new ModelOption($"{ProviderId}-m1", $"{ProviderId} Model 1", ["low", "high"], "low")],
                ["low", "high"],
                $"{ProviderId}-m1",
                "low");
            return Catalog;
        }

        public Task<ModelCatalog> RefreshModelsAsync(CancellationToken ct = default)
        {
            RefreshCount++;
            Catalog = new ModelCatalog(
                ProviderId,
                [
                    new ModelOption($"{ProviderId}-m1", $"{ProviderId} Model 1", ["low", "high"], "low"),
                    new ModelOption($"{ProviderId}-m2", $"{ProviderId} Model 2", ["low", "high"], "low")
                ],
                ["low", "high"],
                $"{ProviderId}-m1",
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
            return Task.FromResult(new TranslationResult("ok", ProviderId, modelId, effort, false, 10, 5, null));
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
