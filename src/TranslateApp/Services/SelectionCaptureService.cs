using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using AgyTranslate.Models;
using WinForms = System.Windows.Forms;

namespace AgyTranslate.Services;

public sealed record CapturedInput(
    TranslationSourceKind Kind,
    string? Text,
    byte[]? ImagePngBytes,
    bool FromClipboardFallback);

public static class SelectionCaptureService
{
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12; // Alt
    private const ushort VkShift = 0x10;
    private const ushort VkLWin = 0x5B;
    private const ushort VkRWin = 0x5C;
    private const ushort VkC = 0x43;

    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;

    private static readonly SemaphoreSlim CaptureLock = new(1, 1);

    public static async Task<CapturedInput?> CaptureSelectionOrClipboardAsync(
        bool allowClipboardFallback = false,
        CancellationToken ct = default)
    {
        if (!await CaptureLock.WaitAsync(0, ct))
            return null;

        try
        {
            // 1. Wait briefly for user to release Alt/Shift/Win modifiers from the global hotkey
            await WaitModifiersReleasedAsync(TimeSpan.FromMilliseconds(260), ct);

            // 2. Snapshot current clipboard so we can restore it cleanly after Ctrl+C
            var snapshot = await RunOnStaAsync(SnapshotClipboard);
            var seqBefore = GetClipboardSequenceNumber();

            // 3. Simulate Ctrl+C via SendInput and verify events were accepted
            if (!SendCtrlC())
                return allowClipboardFallback ? await RunOnStaAsync(() => ReadClipboardPayload(fromFallback: true)) : null;

            // 4. Poll clipboard sequence number for up to 220ms
            var changed = false;
            for (var i = 0; i < 15; i++)
            {
                await Task.Delay(15, ct);
                if (GetClipboardSequenceNumber() != seqBefore)
                {
                    changed = true;
                    break;
                }
            }

            if (changed)
            {
                // Give target app a tiny beat to finish rendering delayed clipboard formats
                await Task.Delay(20, ct);
                var seqAtRead = GetClipboardSequenceNumber();
                var newlyCopied = await RunOnStaAsync(() => ReadClipboardPayload(fromFallback: false));

                // Silently restore user's original clipboard ONLY if no other app modified clipboard in between
                if (snapshot != null && GetClipboardSequenceNumber() == seqAtRead)
                {
                    await RunOnStaAsync(() => RestoreClipboard(snapshot));
                }

                if (newlyCopied != null) return newlyCopied;
            }

            // 5. Only fall back to existing clipboard content when explicitly enabled in settings
            if (!allowClipboardFallback) return null;

            return await RunOnStaAsync(() => ReadClipboardPayload(fromFallback: true));
        }
        finally
        {
            CaptureLock.Release();
        }
    }

    private static async Task WaitModifiersReleasedAsync(TimeSpan maxWait, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)maxWait.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (!IsKeyDown(VkMenu) && !IsKeyDown(VkShift) && !IsKeyDown(VkLWin) && !IsKeyDown(VkRWin))
                return;
            await Task.Delay(15, ct);
        }
    }

    private static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool SendCtrlC()
    {
        var inputs = new List<INPUT>();

        // Ensure Alt/Shift are released in keyboard state if still held
        if (IsKeyDown(VkMenu)) inputs.Add(KeyInput(VkMenu, keyUp: true));
        if (IsKeyDown(VkShift)) inputs.Add(KeyInput(VkShift, keyUp: true));

        inputs.Add(KeyInput(VkControl, keyUp: false));
        inputs.Add(KeyInput(VkC, keyUp: false));
        inputs.Add(KeyInput(VkC, keyUp: true));
        inputs.Add(KeyInput(VkControl, keyUp: true));

        var arr = inputs.ToArray();
        var sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        return sent == arr.Length;
    }

    private static INPUT KeyInput(ushort vk, bool keyUp) => new()
    {
        type = InputKeyboard,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = 0,
                dwFlags = keyUp ? KeyEventFKeyUp : 0,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    private static ClipboardSnapshot? SnapshotClipboard()
    {
        try
        {
            if (WinForms.Clipboard.ContainsText())
                return new ClipboardSnapshot(Text: WinForms.Clipboard.GetText());

            if (WinForms.Clipboard.ContainsImage())
            {
                using var img = WinForms.Clipboard.GetImage();
                if (img != null)
                {
                    using var ms = new MemoryStream();
                    img.Save(ms, ImageFormat.Png);
                    return new ClipboardSnapshot(ImagePng: ms.ToArray());
                }
            }

            if (WinForms.Clipboard.ContainsFileDropList())
            {
                var files = WinForms.Clipboard.GetFileDropList();
                var copy = new string[files.Count];
                files.CopyTo(copy, 0);
                return new ClipboardSnapshot(FileDrops: copy);
            }
        }
        catch
        {
            // Clipboard locked by another process
        }
        return null;
    }

    private static void RestoreClipboard(ClipboardSnapshot snapshot)
    {
        try
        {
            if (snapshot.Text != null)
            {
                WinForms.Clipboard.SetText(snapshot.Text);
            }
            else if (snapshot.ImagePng != null)
            {
                using var ms = new MemoryStream(snapshot.ImagePng);
                using var img = Image.FromStream(ms);
                WinForms.Clipboard.SetImage(img);
            }
            else if (snapshot.FileDrops is { Length: > 0 })
            {
                var sc = new System.Collections.Specialized.StringCollection();
                sc.AddRange(snapshot.FileDrops);
                WinForms.Clipboard.SetFileDropList(sc);
            }
        }
        catch
        {
            // Best-effort restore
        }
    }

    private static CapturedInput? ReadClipboardPayload(bool fromFallback)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (WinForms.Clipboard.ContainsText())
                {
                    var text = WinForms.Clipboard.GetText()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                        return new CapturedInput(TranslationSourceKind.Text, text, null, fromFallback);
                }

                if (WinForms.Clipboard.ContainsImage())
                {
                    using var img = WinForms.Clipboard.GetImage();
                    if (img != null)
                    {
                        using var ms = new MemoryStream();
                        img.Save(ms, ImageFormat.Png);
                        return new CapturedInput(TranslationSourceKind.Image, null, ms.ToArray(), fromFallback);
                    }
                }
                return null;
            }
            catch
            {
                Thread.Sleep(20);
            }
        }
        return null;
    }

    private static Task<T> RunOnStaAsync<T>(Func<T> action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null)
        {
            return dispatcher.InvokeAsync(action).Task;
        }
        return Task.FromResult(action());
    }

    private static Task RunOnStaAsync(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null)
        {
            return dispatcher.InvokeAsync(action).Task;
        }
        action();
        return Task.CompletedTask;
    }

    private sealed record ClipboardSnapshot(
        string? Text = null,
        byte[]? ImagePng = null,
        string[]? FileDrops = null);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}
