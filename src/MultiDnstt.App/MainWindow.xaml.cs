using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MultiDnstt.App;

public partial class MainWindow : Window
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint DwmUseImmersiveDarkMode = 20;

    private static readonly DependencyProperty UseDarkTitleBarProperty = DependencyProperty.Register(
        "UseDarkTitleBar", typeof(bool), typeof(MainWindow),
        new PropertyMetadata(false, (window, _) => ((MainWindow)window).UpdateTitleBar()));

    public MainWindow()
    {
        InitializeComponent();
        SetResourceReference(UseDarkTitleBarProperty, "UseDarkTitleBar");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        // WPF has picked the startup monitor, and the window is still hidden.
        var handle = new WindowInteropHelper(this).Handle;
        var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) &&
            HwndSource.FromHwnd(handle)?.CompositionTarget is { } target)
        {
            var pixels = info.WorkArea;
            var toLogical = target.TransformFromDevice;
            var workArea = new Rect(toLogical.Transform(new Point(pixels.Left, pixels.Top)),
                toLogical.Transform(new Point(pixels.Right, pixels.Bottom)));

            WindowStartupLocation = WindowStartupLocation.Manual;
            MinWidth = Math.Min(MinWidth, workArea.Width);
            MinHeight = Math.Min(MinHeight, workArea.Height);
            Width = Math.Min(Width, workArea.Width);
            Height = Math.Min(Height, workArea.Height);
            Left = workArea.Left + (workArea.Width - Width) / 2;
            Top = workArea.Top + (workArea.Height - Height) / 2;
        }

        UpdateTitleBar();
        base.OnSourceInitialized(e);
    }

    private void UpdateTitleBar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        int useDark = (bool)GetValue(UseDarkTitleBarProperty) ? 1 : 0;
        // Windows versions that don't support the attribute keep their native caption colors.
        _ = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, in useDark, sizeof(int));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, uint attribute, in int value, int size);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Bounds;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
