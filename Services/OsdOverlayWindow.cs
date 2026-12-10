using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace PipeDown.Services;

/// <summary>
/// Apple-styled translucent HUD toast near the bottom of the screen for hotkey feedback.
/// Click-through, non-activating (never steals focus from games), and topmost.
/// </summary>
public sealed class OsdOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private readonly Border _pillBorder;
    private readonly Border _iconCircle;
    private readonly Ellipse _statusDot;
    private readonly TextBlock _statusText;
    private readonly TranslateTransform _slideTransform;
    private readonly DispatcherTimer _hideTimer;
    private bool _allowClose;

    public OsdOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        _slideTransform = new TranslateTransform(0, 0);

        _statusDot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(48, 209, 88)),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        _iconCircle = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(38, 48, 209, 88)),
            Margin = new Thickness(0, 0, 11, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _statusDot
        };

        var captionText = new TextBlock
        {
            Text = "PipeDown",
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Display, Segoe UI"),
            FontSize = 10.5,
            FontWeight = FontWeights.Medium,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(142, 142, 147)),
            Margin = new Thickness(0, 0, 0, 1)
        };

        _statusText = new TextBlock
        {
            Text = "",
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Display, Segoe UI"),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 245, 247))
        };

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(captionText);
        textStack.Children.Add(_statusText);

        var row = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(_iconCircle);
        row.Children.Add(textStack);

        _pillBorder = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(234, 28, 28, 30)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(14, 10, 18, 10),
            MinWidth = 220,
            RenderTransform = _slideTransform,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 24,
                ShadowDepth = 6,
                Opacity = 0.65
            },
            Child = row
        };

        Content = new Grid
        {
            Margin = new Thickness(18),
            IsHitTestVisible = false,
            Children = { _pillBorder }
        };

        _hideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1850)
        };
        _hideTimer.Tick += (_, _) => BeginFadeOut();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyClickThroughTopmostStyles();
    }

    private void ApplyClickThroughTopmostStyles()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST);
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        catch { }
    }

    public void ShowToast(string icon, string statusLine, System.Windows.Media.Color accentColor)
    {
        _hideTimer.Stop();

        _ = icon;
        _statusText.Text = statusLine;
        _statusDot.Fill = new SolidColorBrush(accentColor);
        _iconCircle.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(42, accentColor.R, accentColor.G, accentColor.B));

        BeginAnimation(OpacityProperty, null);
        _slideTransform.BeginAnimation(TranslateTransform.YProperty, null);

        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }

        UpdateLayout();
        PositionBottomCenter();
        ApplyClickThroughTopmostStyles();

        var fadeIn = new DoubleAnimation(1.0, new Duration(TimeSpan.FromMilliseconds(130)))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        var slideUp = new DoubleAnimation(10, 0, new Duration(TimeSpan.FromMilliseconds(150)))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };

        BeginAnimation(OpacityProperty, fadeIn);
        _slideTransform.BeginAnimation(TranslateTransform.YProperty, slideUp);

        _hideTimer.Start();
    }

    private void PositionBottomCenter()
    {
        Rect workArea = SystemParameters.WorkArea;
        double w = ActualWidth > 10 ? ActualWidth : 260;
        double h = ActualHeight > 10 ? ActualHeight : 76;

        Left = workArea.Left + (workArea.Width - w) / 2.0;
        Top = workArea.Bottom - h - 42.0;
    }

    private void BeginFadeOut()
    {
        _hideTimer.Stop();
        var fadeOut = new DoubleAnimation(0.0, new Duration(TimeSpan.FromMilliseconds(240)))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (!_hideTimer.IsEnabled && Opacity <= 0.05)
            {
                Hide();
            }
        };
        BeginAnimation(OpacityProperty, fadeOut);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    public void DisposeClose()
    {
        _allowClose = true;
        _hideTimer.Stop();
        try { Close(); } catch { }
    }
}
