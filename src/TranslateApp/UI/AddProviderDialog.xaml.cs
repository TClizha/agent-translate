using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using AgyTranslate.Models;
using AgyTranslate.Services;

namespace AgyTranslate.UI;

public partial class AddProviderDialog : Window
{
    private const string DefaultJsonTemplate = """
        {
          "id": "kimi-acp",
          "displayName": "Kimi Code (ACP)",
          "shortName": "Kimi",
          "driver": "acp",
          "binaryCandidates": ["kimi.exe", "kimi.cmd", "%USERPROFILE%/.local/bin/kimi.exe"],
          "arguments": ["acp"],
          "workingDirPolicy": "IsolatedEmpty",
          "capabilities": {
            "supportsImageInput": true,
            "supportsEffort": true,
            "supportsDynamicModelCatalog": true,
            "supportsSessionReuse": true
          }
        }
        """;

    private readonly ProviderRegistry _registry;

    public ProviderDefinition? CreatedProvider { get; private set; }

    public AddProviderDialog(ProviderRegistry registry)
    {
        InitializeComponent();
        _registry = registry;
        JsonInputBox.Text = DefaultJsonTemplate;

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

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        var isForm = FormModeRadio.IsChecked == true;
        FormPanel.Visibility = isForm ? Visibility.Visible : Visibility.Collapsed;
        JsonPanel.Visibility = isForm ? Visibility.Collapsed : Visibility.Visible;
        HintLabel.Text = string.Empty;
    }

    private void OnDriverChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (DriverCombo.SelectedItem is not ComboBoxItem item) return;
        var driver = item.Tag?.ToString() ?? "acp";
        switch (driver)
        {
            case "acp":
                ArgsBox.Text = "acp";
                SupportsDynamicModelsCheck.IsChecked = true;
                break;
            case "codex-app-server":
                ArgsBox.Text = "app-server -c features.apps=false";
                SupportsDynamicModelsCheck.IsChecked = true;
                break;
            case "claude-stream-json":
                ArgsBox.Text = "";
                SupportsDynamicModelsCheck.IsChecked = false;
                break;
            case "pi-rpc":
                ArgsBox.Text = "--mode rpc --no-session --no-tools";
                SupportsDynamicModelsCheck.IsChecked = true;
                break;
        }
    }

    private async void OnCopyAiPromptClick(object sender, RoutedEventArgs e)
    {
        var prompt = """
            请帮我为 AgentTranslate 生成一个声明式 Provider JSON 预设（只输出纯 JSON），用于接入本地 CLI Agent：[在这里填你想接入的 CLI 名称，如 Kimi Code / OpenCode / Gemini CLI]。

            支持的 driver 仅限以下 4 种：
            - "acp"（标准 Agent Client Protocol）
            - "codex-app-server"（Codex App Server）
            - "claude-stream-json"（Claude Code 双向 stream-json）
            - "pi-rpc"（Pi 双向 JSONL RPC）

            参考模板：
            """ + "\n```json\n" + DefaultJsonTemplate + "\n```";

        try
        {
            System.Windows.Clipboard.SetText(prompt);
            CopyAiPromptBtn.Content = "✓ 已复制提示词";
            await Task.Delay(1500);
            CopyAiPromptBtn.Content = "📋 复制 AI 生成模板";
        }
        catch { }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (JsonModeRadio.IsChecked == true)
            {
                CreatedProvider = _registry.SaveCustomPresetJson(JsonInputBox.Text);
            }
            else
            {
                var id = IdBox.Text.Trim().ToLowerInvariant();
                var displayName = DisplayNameBox.Text.Trim();
                var shortName = string.IsNullOrWhiteSpace(ShortNameBox.Text) ? displayName : ShortNameBox.Text.Trim();
                var driver = (DriverCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "acp";

                var binaries = BinariesBox.Text
                    .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();

                if (binaries.Count == 0)
                    throw new ArgumentException("请至少填写一个 CLI 可执行文件名或绝对路径（如 kimi.exe, kimi.cmd）。");

                var args = SplitArguments(ArgsBox.Text);
                var def = new ProviderDefinition
                {
                    Id = id,
                    DisplayName = displayName,
                    ShortName = shortName,
                    Driver = driver,
                    BinaryCandidates = binaries,
                    Arguments = args,
                    WorkingDirPolicy = WorkingDirectoryPolicy.IsolatedEmpty,
                    Capabilities = new EngineCapabilities(
                        SupportsImageInput: SupportsImageCheck.IsChecked == true,
                        SupportsEffort: SupportsEffortCheck.IsChecked == true,
                        SupportsDynamicModelCatalog: SupportsDynamicModelsCheck.IsChecked == true,
                        SupportsSessionReuse: true),
                    EnabledByDefault = true
                };

                CreatedProvider = _registry.SaveCustomPreset(def);
            }

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            HintLabel.Text = ex.Message;
        }
    }

    private static List<string> SplitArguments(string raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        foreach (var ch in raw)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
