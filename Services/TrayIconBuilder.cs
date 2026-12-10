using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PipeDown.Services;

/// <summary>
/// Loads PipeDown brand icons for the WPF window, taskbar, and system tray (Active vs Bypassed states).
/// </summary>
public static class TrayIconBuilder
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static ImageSource CreateWindowIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/PipeDown.ico", UriKind.Absolute);
            var img = BitmapFrame.Create(uri);
            img.Freeze();
            return img;
        }
        catch
        {
            string diskIco = Path.Combine(AppContext.BaseDirectory, "PipeDown.ico");
            if (File.Exists(diskIco))
            {
                var img = BitmapFrame.Create(new Uri(diskIco, UriKind.Absolute));
                img.Freeze();
                return img;
            }
            return new BitmapImage();
        }
    }

    public static Icon CreateTrayIcon(bool active)
    {
        using Bitmap baseBmp = LoadBrandBitmap(64);
        using var composed = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(composed))
        {
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(System.Drawing.Color.Transparent);

            if (active)
            {
                g.DrawImage(baseBmp, new Rectangle(0, 0, 64, 64));
            }
            else
            {
                // Desaturate & slightly dim when Bypassed so tray status is unmistakable at a glance
                var cm = new ColorMatrix(new float[][]
                {
                    [0.24f, 0.24f, 0.24f, 0f, 0f],
                    [0.42f, 0.42f, 0.42f, 0f, 0f],
                    [0.14f, 0.14f, 0.14f, 0f, 0f],
                    [0f,    0f,    0f,    0.85f, 0f],
                    [0.04f, 0.05f, 0.07f, 0f, 1f]
                });
                using var ia = new ImageAttributes();
                ia.SetColorMatrix(cm);
                g.DrawImage(
                    baseBmp,
                    new Rectangle(0, 0, 64, 64),
                    0, 0, baseBmp.Width, baseBmp.Height,
                    GraphicsUnit.Pixel,
                    ia);
            }

            // Crisp corner status indicator dot (Apple Green = Active, Apple Red = Bypassed)
            var dotFill = active
                ? System.Drawing.Color.FromArgb(255, 48, 209, 88)
                : System.Drawing.Color.FromArgb(255, 255, 69, 58);
            using var ringBrush = new SolidBrush(System.Drawing.Color.FromArgb(245, 10, 13, 20));
            using var dotBrush = new SolidBrush(dotFill);
            g.FillEllipse(ringBrush, 42, 42, 22, 22);
            g.FillEllipse(dotBrush, 45, 45, 16, 16);
        }

        IntPtr hIcon = composed.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static Bitmap LoadBrandBitmap(int targetSize)
    {
        try
        {
            var sri = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/PipeDown_Logo.png", UriKind.Absolute));
            if (sri?.Stream != null)
            {
                using var stream = sri.Stream;
                using var raw = new Bitmap(stream);
                return new Bitmap(raw, new System.Drawing.Size(targetSize, targetSize));
            }
        }
        catch { }

        string diskIco = Path.Combine(AppContext.BaseDirectory, "PipeDown.ico");
        if (File.Exists(diskIco))
        {
            try
            {
                using var ico = new Icon(diskIco, 48, 48);
                using var bmp = ico.ToBitmap();
                return new Bitmap(bmp, new System.Drawing.Size(targetSize, targetSize));
            }
            catch { }
        }

        var fallback = new Bitmap(targetSize, targetSize, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(fallback);
        g.Clear(System.Drawing.Color.FromArgb(255, 18, 23, 34));
        return fallback;
    }
}
