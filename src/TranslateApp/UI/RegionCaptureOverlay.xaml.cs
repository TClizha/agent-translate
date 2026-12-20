using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AgyTranslate.Services;
using WpfPoint = System.Windows.Point;

namespace AgyTranslate.UI;

public sealed record RegionCaptureResult(byte[] PngBytes, System.Drawing.Point AnchorScreenPoint);

public partial class RegionCaptureOverlay : Window
{
    private readonly VirtualDesktopCapture _capture;
    private bool _isDragging;
    private WpfPoint _startDip;
    private System.Drawing.Point _startPhysical;
    private System.Drawing.Point _endPhysical;

    public RegionCaptureResult? Result { get; private set; }

    public RegionCaptureOverlay(VirtualDesktopCapture capture)
    {
        InitializeComponent();
        _capture = capture;
        BackdropImage.Source = ScreenCaptureHelper.ToBitmapSource(capture.Bitmap);
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // Position strictly in physical pixels across all monitors
        var hwnd = new WindowInteropHelper(this).Handle;
        var b = _capture.PhysicalBounds;
        SetWindowPos(hwnd, new IntPtr(-1), b.Left, b.Top, b.Width, b.Height, SwpShowWindow);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateDimCutout(Rect.Empty);

        // Center hint banner on the monitor where the cursor currently is (not across dual-monitor bezel seam)
        var cursorScreen = System.Windows.Forms.Screen.FromPoint(GetCursorPhysicalPos());
        var b = _capture.PhysicalBounds;
        var scaleX = b.Width > 0 ? ActualWidth / b.Width : 1.0;
        var scaleY = b.Height > 0 ? ActualHeight / b.Height : 1.0;
        var monLeftDip = (cursorScreen.Bounds.Left - b.Left) * scaleX;
        var monTopDip = (cursorScreen.Bounds.Top - b.Top) * scaleY;
        var monWidthDip = cursorScreen.Bounds.Width * scaleX;

        HintBanner.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var bannerW = HintBanner.DesiredSize.Width > 0 ? HintBanner.DesiredSize.Width : 340;
        Canvas.SetLeft(HintBanner, monLeftDip + Math.Max(20, (monWidthDip - bannerW) / 2));
        Canvas.SetTop(HintBanner, monTopDip + 24);

        Activate();
        Focus();
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Result = null;
            DialogResult = false;
            Close();
        }
    }

    private void OnRightMouseDown(object sender, MouseButtonEventArgs e)
    {
        Result = null;
        DialogResult = false;
        Close();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDragging = true;
        _startDip = e.GetPosition(this);
        _startPhysical = GetCursorPhysicalPos();
        _endPhysical = _startPhysical;
        CaptureMouse();
        HintBanner.Visibility = Visibility.Collapsed;
        SelectionFrame.Visibility = Visibility.Visible;
        SizeBadge.Visibility = Visibility.Visible;
        UpdateSelectionVisual(_startDip);
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging) return;
        _endPhysical = GetCursorPhysicalPos();
        UpdateSelectionVisual(e.GetPosition(this));
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ReleaseMouseCapture();
        _endPhysical = GetCursorPhysicalPos();

        var b = _capture.PhysicalBounds;
        var left = Math.Min(_startPhysical.X, _endPhysical.X) - b.Left;
        var top = Math.Min(_startPhysical.Y, _endPhysical.Y) - b.Top;
        var width = Math.Abs(_endPhysical.X - _startPhysical.X);
        var height = Math.Abs(_endPhysical.Y - _startPhysical.Y);

        if (width >= 6 && height >= 6)
        {
            try
            {
                var png = ScreenCaptureHelper.CropToPng(_capture.Bitmap, new Rectangle(left, top, width, height));
                var anchor = new System.Drawing.Point(
                    Math.Min(_startPhysical.X, _endPhysical.X),
                    Math.Max(_startPhysical.Y, _endPhysical.Y) + 12);
                Result = new RegionCaptureResult(png, anchor);
                DialogResult = true;
            }
            catch
            {
                Result = null;
                DialogResult = false;
            }
        }
        else
        {
            Result = null;
            DialogResult = false;
        }

        Close();
    }

    private void UpdateSelectionVisual(WpfPoint currentDip)
    {
        var x = Math.Min(_startDip.X, currentDip.X);
        var y = Math.Min(_startDip.Y, currentDip.Y);
        var w = Math.Abs(currentDip.X - _startDip.X);
        var h = Math.Abs(currentDip.Y - _startDip.Y);

        Canvas.SetLeft(SelectionFrame, x);
        Canvas.SetTop(SelectionFrame, y);
        SelectionFrame.Width = w;
        SelectionFrame.Height = h;

        var physW = Math.Abs(_endPhysical.X - _startPhysical.X);
        var physH = Math.Abs(_endPhysical.Y - _startPhysical.Y);
        SizeText.Text = $"{physW} × {physH}";

        Canvas.SetLeft(SizeBadge, x);
        Canvas.SetTop(SizeBadge, y >= 30 ? y - 28 : y + h + 6);

        UpdateDimCutout(new Rect(x, y, w, h));
    }

    private void UpdateDimCutout(Rect cutout)
    {
        var full = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight));
        if (cutout.IsEmpty || cutout.Width < 1 || cutout.Height < 1)
        {
            DimOverlay.Data = full;
            return;
        }

        var hole = new RectangleGeometry(cutout);
        DimOverlay.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole);
    }

    private static System.Drawing.Point GetCursorPhysicalPos()
    {
        GetCursorPos(out var pt);
        return new System.Drawing.Point(pt.X, pt.Y);
    }

    private const uint SwpShowWindow = 0x0040;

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
