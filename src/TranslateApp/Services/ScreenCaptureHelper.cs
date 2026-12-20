using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using WinForms = System.Windows.Forms;

namespace AgyTranslate.Services;

public sealed record VirtualDesktopCapture(
    Bitmap Bitmap,
    Rectangle PhysicalBounds) : IDisposable
{
    public void Dispose() => Bitmap.Dispose();
}

public static class ScreenCaptureHelper
{
    public static VirtualDesktopCapture CaptureVirtualDesktop()
    {
        var bounds = WinForms.SystemInformation.VirtualScreen;
        var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }
        return new VirtualDesktopCapture(bmp, bounds);
    }

    public static BitmapSource ToBitmapSource(Bitmap bitmap)
    {
        var hBitmap = bitmap.GetHbitmap();
        try
        {
            var src = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    public static byte[] CropToPng(Bitmap source, Rectangle relativePhysicalRect)
    {
        var clamped = Rectangle.Intersect(
            new Rectangle(0, 0, source.Width, source.Height),
            relativePhysicalRect);

        if (clamped.Width < 2 || clamped.Height < 2)
            throw new InvalidOperationException("选区过小。");

        using var cropped = source.Clone(clamped, PixelFormat.Format32bppArgb);
        using var ms = new MemoryStream();
        cropped.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
