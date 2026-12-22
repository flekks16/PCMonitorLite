using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
namespace PCMonitorLite;
public partial class OverlayWindow : Window
{
 [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
 public OverlayWindow() { InitializeComponent(); }
 private void Overlay_Loaded(object sender, RoutedEventArgs e) { /* Capture exclusion is controlled by the user's setting in MainWindow. */ }
 public void SetCaptureExclusion(bool enabled) { var h = new WindowInteropHelper(this).Handle; SetWindowDisplayAffinity(h, enabled ? 0x00000011u : 0u); }
 public void SetValues(string cpu, string cpuLoad, string gpu, string gpuLoad, string ram, string vram) => Dispatcher.Invoke(() => { CpuValue.Text=cpu; CpuLoadValue.Text=cpuLoad; GpuValue.Text=gpu; GpuLoadValue.Text=gpuLoad; RamValue.Text=ram; VramValue.Text="VRAM "+vram; });
 public void SetOpacity(double value) => Glass.Opacity = value;
 private void Overlay_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e) { if(e.ButtonState==System.Windows.Input.MouseButtonState.Pressed) DragMove(); }
}