using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Interop;

namespace PCMonitorLite;

public partial class OverlayWindow : Window
{
    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

    private const int GwlExStyle = -20;
    private const long WsExNoActivate = 0x08000000L;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr newValue);

    private const string SettingsPath = @"Software\flekks";

    public OverlayWindow()
    {
        InitializeComponent();
        Closing += (_, _) => SavePosition();
    }

    private void Overlay_Loaded(object sender, RoutedEventArgs e)
    {
        // Keep mouse dragging non-activating so the game remains the foreground process.
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            Marshal.SetLastPInvokeError(0);
            IntPtr extendedStyle = GetWindowLongPtr(handle, GwlExStyle);
            int readError = Marshal.GetLastPInvokeError();
            if (readError != 0)
            {
                System.Diagnostics.Debug.WriteLine("Could not read the overlay extended window style: " + readError);
            }
            else
            {
                Marshal.SetLastPInvokeError(0);
                SetWindowLongPtr(
                    handle,
                    GwlExStyle,
                    new IntPtr(extendedStyle.ToInt64() | WsExNoActivate));
                int writeError = Marshal.GetLastPInvokeError();
                if (writeError != 0)
                    System.Diagnostics.Debug.WriteLine("Could not set the overlay no-activate style: " + writeError);
            }
        }

        RestorePosition();
    }

    private void RestorePosition()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsPath);
            if (key is null
                || !TryReadCoordinate(key, "OverlayLeft", out double savedLeft)
                || !TryReadCoordinate(key, "OverlayTop", out double savedTop))
                return;

            // Keep the overlay reachable if the monitor layout changed since the last run.
            double minLeft = SystemParameters.VirtualScreenLeft;
            double minTop = SystemParameters.VirtualScreenTop;
            double maxLeft = Math.Max(minLeft, minLeft + SystemParameters.VirtualScreenWidth - Width);
            double maxTop = Math.Max(minTop, minTop + SystemParameters.VirtualScreenHeight - Height);

            Left = Math.Clamp(savedLeft, minLeft, maxLeft);
            Top = Math.Clamp(savedTop, minTop, maxTop);
        }
        catch
        {
            // Position persistence is optional; invalid or inaccessible settings must not block the overlay.
        }
    }

    private static bool TryReadCoordinate(RegistryKey key, string name, out double value)
    {
        value = 0;
        var stored = key.GetValue(name);
        if (stored is not string text)
            return false;

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);
    }

    private void SavePosition()
    {
        if (!double.IsFinite(Left) || !double.IsFinite(Top))
            return;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsPath);
            key?.SetValue("OverlayLeft", Left.ToString("R", CultureInfo.InvariantCulture), RegistryValueKind.String);
            key?.SetValue("OverlayTop", Top.ToString("R", CultureInfo.InvariantCulture), RegistryValueKind.String);
        }
        catch
        {
            // Failure to save the optional position must not interrupt application shutdown.
        }
    }

    public void SetCaptureExclusion(bool enabled)
    {
        // The overlay can be configured before Show() creates its HWND.
        // EnsureHandle() creates it so Display Affinity is applied on the first opening too.
        var handle = new WindowInteropHelper(this).EnsureHandle();
        Marshal.SetLastPInvokeError(0);
        if (!SetWindowDisplayAffinity(handle, enabled ? 0x00000011u : 0u))
        {
            int error = Marshal.GetLastPInvokeError();
            System.Diagnostics.Debug.WriteLine(
                "Could not update overlay capture exclusion (enabled=" + enabled + "): " + error);
        }
    }

    public void SetValues(string cpu, string cpuLoad, string gpu, string gpuLoad, string ram, string vram)
    {
        Dispatcher.Invoke(() =>
        {
            CpuValue.Text = cpu;
            CpuLoadValue.Text = cpuLoad;
            GpuValue.Text = gpu;
            GpuLoadValue.Text = gpuLoad;
            RamValue.Text = ram;
            VramValue.Text = "VRAM " + vram;
        });
    }

    public void SetOpacity(double value) => Glass.Opacity = value;

    private void Overlay_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState != System.Windows.Input.MouseButtonState.Pressed)
            return;

        DragMove();
        SavePosition();
    }
}
