using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using LibreHardwareMonitor.Hardware;

namespace PCMonitorLite;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0x50434D; private const uint ModNoRepeat = 0x4000; private const uint VkF10 = 0x79; private const int WmHotkey = 0x0312;
    private readonly Computer _computer = new() { IsCpuEnabled=true, IsGpuEnabled=true, IsMemoryEnabled=true, IsStorageEnabled=true, IsNetworkEnabled=true };
    private readonly DispatcherTimer _timer = new() { Interval=TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _processTimer = new() { Interval=TimeSpan.FromSeconds(3) };
    private readonly Queue<(DateTime Time,double? Cpu,double? Gpu,double? CpuTemp,double? GpuTemp)> _history = new();
    private readonly Dictionary<int,TimeSpan> _procCpu = new(); private DateTime _lastProc=DateTime.UtcNow;
    private long _lastRecv, _lastSent; private DateTime _lastNet=DateTime.UtcNow, _lastPing=DateTime.MinValue; private bool _netPrimed, _pingPending;
    private HwndSource? _source; private OverlayWindow? _overlay; private bool _changing;
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Auto)]
    private sealed class MEMORYSTATUSEX { public uint dwLength=(uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)); public uint dwMemoryLoad; public ulong ullTotalPhys; public ulong ullAvailPhys; public ulong ullTotalPageFile; public ulong ullAvailPageFile; public ulong ullTotalVirtual; public ulong ullAvailVirtual; public ulong ullAvailExtendedVirtual; }
    [DllImport("kernel32.dll", CharSet=CharSet.Auto, SetLastError=true)] private static extern bool GlobalMemoryStatusEx([In,Out] MEMORYSTATUSEX lpBuffer);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool RegisterHotKey(IntPtr hWnd,int id,uint fsModifiers,uint vk);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool UnregisterHotKey(IntPtr hWnd,int id);

    public MainWindow()
    {
        InitializeComponent();
        try { _computer.Open(); StatusText.Text="Датчики и системная телеметрия запущены."; }
        catch(Exception ex) { StatusText.Text="Ошибка инициализации датчиков: "+ex.Message; }
        SourceInitialized += (_,_) => { var h=new WindowInteropHelper(this).Handle; _source=HwndSource.FromHwnd(h); _source?.AddHook(WndProc); if(!RegisterHotKey(h,HotkeyId,ModNoRepeat,VkF10)) StatusText.Text="F10 занята другой программой; используйте кнопку оверлея."; };
        _timer.Tick += (_,_) => UpdateReadings(); _timer.Start(); _processTimer.Tick += (_,_)=>UpdateProcesses(); _processTimer.Start();
        UpdateReadings(); UpdateProcesses();
    }
    private void Window_Loaded(object sender,RoutedEventArgs e)
    {
        AutoStartCheck.IsChecked=IsAutoStartEnabled();
        UpdateSecondaryCardColumns();
    }

    private void SecondaryCardsGrid_SizeChanged(object sender,SizeChangedEventArgs e) => UpdateSecondaryCardColumns();

    private void UpdateSecondaryCardColumns()
    {
        // Keep four compact cards on wide layouts and switch to a 2x2 grid on narrow windows.
        SecondaryCardsGrid.Columns = SecondaryCardsGrid.ActualWidth < 900 ? 2 : 4;
    }
    private IntPtr WndProc(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp,ref bool handled) { if(msg==WmHotkey && wp.ToInt32()==HotkeyId) { ToggleOverlay(); handled=true; } return IntPtr.Zero; }
    private void RefreshButton_Click(object s,RoutedEventArgs e)=>UpdateReadings();
    private void OverlayButton_Click(object s,RoutedEventArgs e)=>ToggleOverlay();
    private void ToggleOverlay() { if(_overlay?.IsVisible==true) { _overlay.Hide(); OverlayButton.Content="Оверлей · F10"; return; } if(_overlay is null) { _overlay=new OverlayWindow(); _overlay.Closed+=(_,_)=>{_overlay=null;OverlayButton.Content="Оверлей · F10";}; } _overlay.SetOpacity(OpacitySlider.Value/100d); _overlay.SetCaptureExclusion(HideCaptureCheck.IsChecked==true); _overlay.Show(); OverlayButton.Content="Скрыть · F10"; }

    private void UpdateReadings()
    {
        try {
            _computer.Accept(new UpdateVisitor()); var sensors=EnumerateSensors(_computer.Hardware).ToList();
            float? cpuT=Find(sensors,HardwareType.Cpu,SensorType.Temperature,"CPU Package")??Find(sensors,HardwareType.Cpu,SensorType.Temperature);
            float? cpuL=Find(sensors,HardwareType.Cpu,SensorType.Load,"CPU Total")??Find(sensors,HardwareType.Cpu,SensorType.Load);
            float? cpuF=Find(sensors,HardwareType.Cpu,SensorType.Clock,"CPU Core #1")??Find(sensors,HardwareType.Cpu,SensorType.Clock);
            float? cpuP=Find(sensors,HardwareType.Cpu,SensorType.Power,"CPU Package")??Find(sensors,HardwareType.Cpu,SensorType.Power);
            float? gpuT=Find(sensors,HardwareType.GpuNvidia,SensorType.Temperature)??Find(sensors,HardwareType.GpuAmd,SensorType.Temperature);
            float? gpuL=Find(sensors,HardwareType.GpuNvidia,SensorType.Load,"GPU Core")??Find(sensors,HardwareType.GpuAmd,SensorType.Load);
            float? gpuF=Find(sensors,HardwareType.GpuNvidia,SensorType.Clock)??Find(sensors,HardwareType.GpuAmd,SensorType.Clock);
            float? vram=Find(sensors,HardwareType.GpuNvidia,SensorType.SmallData,"GPU Memory Used")??Find(sensors,HardwareType.GpuNvidia,SensorType.Data,"GPU Memory Used");
            float? vramTotal=Find(sensors,HardwareType.GpuNvidia,SensorType.SmallData,"GPU Memory Total")??Find(sensors,HardwareType.GpuNvidia,SensorType.Data,"GPU Memory Total");
            float? gpuP=Find(sensors,HardwareType.GpuNvidia,SensorType.Power)??Find(sensors,HardwareType.GpuAmd,SensorType.Power);
            float? diskT=Find(sensors,HardwareType.Storage,SensorType.Temperature);
            var mem=new MEMORYSTATUSEX(); GlobalMemoryStatusEx(mem); double total=mem.ullTotalPhys/1073741824d, free=mem.ullAvailPhys/1073741824d, used=total-free;
            CpuTemp.Text=FmtTemp(cpuT); CpuDetails.Text=$"Загрузка {Fmt(cpuL)} · Частота {FmtClock(cpuF)}";
            GpuTemp.Text=FmtTemp(gpuT); GpuDetails.Text=$"Загрузка {Fmt(gpuL)} · Частота {FmtClock(gpuF)}";
            UpdateTemperatureRing(CpuTempRing,cpuT); UpdateTemperatureRing(GpuTempRing,gpuT);
            CpuExtraSensors.Text=FormatExtraSensors(sensors,HardwareType.Cpu);
            GpuExtraSensors.Text=FormatExtraSensors(sensors,HardwareType.GpuNvidia,HardwareType.GpuAmd);
            CpuLoadBar.Visibility=cpuL.HasValue?Visibility.Visible:Visibility.Collapsed;
            GpuLoadBar.Visibility=gpuL.HasValue?Visibility.Visible:Visibility.Collapsed;
            if(cpuL.HasValue) CpuLoadBar.Value=Math.Clamp(cpuL.Value,0,100);
            if(gpuL.HasValue) GpuLoadBar.Value=Math.Clamp(gpuL.Value,0,100);
            VramUsed.Text=vram.HasValue?FmtData(vram):"Н/Д"; VramDetails.Text=vramTotal.HasValue?$"из {FmtData(vramTotal)}": "Датчик видеопамяти";
            double ramPercent=Math.Clamp(used/Math.Max(total,1)*100,0,100);
            RamUsed.Text=$"{used:0.0} / {total:0.0} GB"; RamPercent.Text=$"Использование {ramPercent:0}% · доступно {free:0.0} GB";
            RamUsageBar.Value=ramPercent;
            RamExtra.Text=$"Физическая память: {total:0.0} GB{Environment.NewLine}Занято: {used:0.0} GB{Environment.NewLine}Доступно: {free:0.0} GB{Environment.NewLine}Загрузка: {ramPercent:0}%";
            double commitTotal=mem.ullTotalPageFile/1073741824d, commitFree=mem.ullAvailPageFile/1073741824d, commitUsed=Math.Max(0,commitTotal-commitFree);
            double commitPercent=commitTotal>0?Math.Clamp(commitUsed/commitTotal*100,0,100):0;
            VirtualMemoryUsed.Text=$"{commitUsed:0.0} / {commitTotal:0.0} GB";
            VirtualMemoryPercent.Text=commitTotal>0?$"Выделено {commitPercent:0}% · лимит доступен {commitFree:0.0} GB":"Commit: Н/Д";
            VirtualMemoryBar.Visibility=commitTotal>0?Visibility.Visible:Visibility.Collapsed;
            if(commitTotal>0)VirtualMemoryBar.Value=commitPercent;
            DiskTemp.Text=FmtTemp(diskT);
            var drive=DriveInfo.GetDrives().FirstOrDefault(d=>d.IsReady&&d.DriveType==DriveType.Fixed);
            if(drive is null)
            {
                DiskInfo.Text="Логический том недоступен"; DiskUsageBar.Visibility=Visibility.Collapsed;
                DiskExtra.Text="Не удалось получить сведения о доступном томе.";
            }
            else
            {
                double driveTotal=drive.TotalSize/1073741824d, driveFree=drive.AvailableFreeSpace/1073741824d;
                double driveUsed=Math.Max(0,driveTotal-driveFree), drivePercent=driveTotal>0?Math.Clamp(driveUsed/driveTotal*100,0,100):0;
                DiskInfo.Text=$"{drive.Name} · занято {driveUsed:0.0} / {driveTotal:0.0} GB · свободно {driveFree:0.0} GB";
                DiskUsageBar.Visibility=Visibility.Visible; DiskUsageBar.Value=drivePercent;
                var wearSensor=sensors.FirstOrDefault(s=>s.Type==HardwareType.Storage&&s.Sensor.Name.Contains("Percentage Used",StringComparison.OrdinalIgnoreCase)&&s.Sensor.Value.HasValue).Sensor;
                DiskWear.Text=wearSensor?.Value is float wear?$"Износ ресурса: {wear:0}% использовано":"Износ ресурса: датчик недоступен";
                DiskExtra.Text=$"Логический том: {drive.Name}{Environment.NewLine}Занято: {driveUsed:0.0} GB ({drivePercent:0}%){Environment.NewLine}Свободно: {driveFree:0.0} GB{Environment.NewLine}Общий объём: {driveTotal:0.0} GB{Environment.NewLine}Температура физического накопителя: {FmtTemp(diskT)}{Environment.NewLine}Износ ресурса: {(wearSensor?.Value is float w?$"{w:0}% использовано":"нет достоверного датчика")}";
            }
            UpdateNetwork();
            var fans=sensors.Where(x=>x.Sensor.SensorType==SensorType.Fan&&x.Sensor.Value.HasValue).Select(x=>$"{x.Sensor.Name}: {x.Sensor.Value:0} RPM").ToList(); FanInfo.Text=fans.Count>0?string.Join(" · ",fans.Take(3)):"Обороты: датчик не предоставлен";
            PowerInfo.Text=$"Мощность CPU {FmtPower(cpuP)} · GPU {FmtPower(gpuP)}";
            var throttle=sensors.Any(x=>x.Sensor.SensorType==SensorType.Control&&x.Sensor.Name.Contains("thrott",StringComparison.OrdinalIgnoreCase)&&x.Sensor.Value>0); ThrottleInfo.Text=throttle?"Обнаружен активный индикатор ограничения": "Троттлинг: отдельный датчик не предоставлен";
            _history.Enqueue((DateTime.Now,cpuL,gpuL,cpuT,gpuT)); while(_history.Count>900) _history.Dequeue(); DrawHistory(); DrawMiniHistories();
            _overlay?.SetValues(FmtTemp(cpuT),Fmt(cpuL),FmtTemp(gpuT),Fmt(gpuL),$"{used:0.0}G",vram.HasValue?FmtData(vram):"Н/Д");
            if(GameOnlyCheck.IsChecked==true && _overlay?.IsVisible==true && !IsGameRunning()) _overlay.Hide();
            if(GameOnlyCheck.IsChecked==true && _overlay is not null && !_overlay.IsVisible && IsGameRunning()) _overlay.Show();
            StatusText.Text=$"{DateTime.Now:HH:mm:ss} · опрос 1 сек · F10 оверлей · значения Н/Д означают отсутствие доступного датчика";
        } catch(Exception ex) { StatusText.Text="Ошибка телеметрии: "+ex.Message; }
    }
    private async void UpdateNetwork() { try { long rx=0,tx=0; foreach(var n in NetworkInterface.GetAllNetworkInterfaces()) { if(n.OperationalStatus!=OperationalStatus.Up||n.NetworkInterfaceType==NetworkInterfaceType.Loopback)continue; var st=n.GetIPv4Statistics(); rx+=st.BytesReceived; tx+=st.BytesSent; } var now=DateTime.UtcNow; double sec=Math.Max((now-_lastNet).TotalSeconds,.1); if(_netPrimed) { NetDown.Text=$"↓ {Math.Max(0,rx-_lastRecv)/sec/1024:0} KB/s"; NetUp.Text=$"↑ {Math.Max(0,tx-_lastSent)/sec/1024:0} KB/s"; } _lastRecv=rx;_lastSent=tx;_lastNet=now;_netPrimed=true; if(!_pingPending && (now-_lastPing).TotalSeconds>=5) { _pingPending=true; _lastPing=now; try { using var ping=new Ping(); var reply=await ping.SendPingAsync("1.1.1.1",500); PingText.Text=reply.Status==IPStatus.Success?$"Ping {reply.RoundtripTime} ms":"Ping недоступен"; } catch { PingText.Text="Ping недоступен"; } finally { _pingPending=false; } } } catch { PingText.Text="Ping недоступен"; } }
    private void UpdateProcesses() { try { var now=DateTime.UtcNow; double sec=Math.Max((now-_lastProc).TotalSeconds,.1); var procs=Process.GetProcesses(); var current=new Dictionary<int,TimeSpan>(); var list=new List<ProcRow>(); foreach(var p in procs) { try { var t=p.TotalProcessorTime; double cpu=0; if(_procCpu.TryGetValue(p.Id,out var old)) cpu=(t-old).TotalMilliseconds/sec/Environment.ProcessorCount; current[p.Id]=t; if(cpu>.15) list.Add(new ProcRow(p.ProcessName,$"CPU {cpu:0.0}%")); } catch{} } _procCpu.Clear(); foreach(var kv in current)_procCpu[kv.Key]=kv.Value; _lastProc=now; ProcessList.ItemsSource=list.OrderByDescending(x=>double.TryParse(x.Cpu.Replace("CPU ","").Replace("%",""),out var n)?n:0).Take(6).ToList(); foreach(var p in procs)p.Dispose(); } catch{} }
    private static string FormatExtraSensors(List<(HardwareType Type,ISensor Sensor)> sensors,params HardwareType[] hardwareTypes)
    {
        var items=sensors
            .Where(x=>hardwareTypes.Contains(x.Type)
                && x.Sensor.Value.HasValue
                && x.Sensor.SensorType is SensorType.Temperature or SensorType.Clock or SensorType.Power)
            .Select(x=>
            {
                string unit=x.Sensor.SensorType switch
                {
                    SensorType.Temperature=>"°C",
                    SensorType.Clock=>"MHz",
                    SensorType.Power=>"W",
                    _=>string.Empty
                };
                return $"{x.Sensor.Name}: {x.Sensor.Value:0.0} {unit}";
            })
            .Distinct()
            .Take(8)
            .ToList();
        return items.Count>0?string.Join(Environment.NewLine,items):"Дополнительные датчики не предоставлены оборудованием.";
    }

    private static void UpdateTemperatureRing(System.Windows.Shapes.Path ring,float? temperature)
    {
        if(!temperature.HasValue || float.IsNaN(temperature.Value) || float.IsInfinity(temperature.Value))
        {
            ring.Data=null;
            ring.Visibility=Visibility.Collapsed;
            return;
        }
        ring.Visibility=Visibility.Visible;
        // The ring is a visual 0–100 °C scale only; warning thresholds are configured separately.
        double fraction=Math.Clamp(temperature.Value/100d,0d,0.999d);
        double angle=-90d+360d*fraction;
        const double center=44d, radius=36d;
        double radians=angle*Math.PI/180d;
        var end=new Point(center+radius*Math.Cos(radians),center+radius*Math.Sin(radians));
        var geometry=new PathGeometry();
        var figure=new PathFigure { StartPoint=new Point(center,center-radius), IsClosed=false };
        figure.Segments.Add(new ArcSegment(end,new Size(radius,radius),0,fraction>0.5,SweepDirection.Clockwise,true));
        geometry.Figures.Add(figure);
        ring.Data=geometry;
    }

    private void DrawHistory()
    {
        HistoryCanvas.Children.Clear();
        var data=_history.ToArray();
        if(data.Length<2||HistoryCanvas.ActualWidth<10)return;
        double w=HistoryCanvas.ActualWidth,h=HistoryCanvas.ActualHeight;
        AddLine(data.Select(x=>x.Cpu).ToArray(),w,h,Brushes.DeepSkyBlue);
        AddLine(data.Select(x=>x.Gpu).ToArray(),w,h,Brushes.MediumSpringGreen);
        HistoryCaption.Text=$"CPU / GPU · {data.Length}s";
    }

    private void AddLine(double?[] vals,double w,double h,Brush brush)
    {
        Polyline? segment=null;
        int start=Math.Max(0,vals.Length-900);
        for(int i=start;i<vals.Length;i++)
        {
            if(!vals[i].HasValue || double.IsNaN(vals[i]!.Value) || double.IsInfinity(vals[i]!.Value))
            {
                segment=null;
                continue;
            }
            segment??=new Polyline{Stroke=brush,StrokeThickness=1.6,Opacity=.9};
            double x=(i-start)/(double)Math.Max(1,vals.Length-start-1)*w;
            double y=h-Math.Clamp(vals[i]!.Value,0,100)/100*h;
            segment.Points.Add(new Point(x,y));
            if(!HistoryCanvas.Children.Contains(segment)) HistoryCanvas.Children.Add(segment);
        }
    }

    private void DrawMiniHistories()
    {
        DrawMiniHistory(CpuMiniHistory,_history.Select(x=>x.CpuTemp).ToArray(),Brushes.MediumPurple);
        DrawMiniHistory(GpuMiniHistory,_history.Select(x=>x.GpuTemp).ToArray(),Brushes.MediumPurple);
    }

    private static void DrawMiniHistory(Canvas canvas,double?[] values,Brush brush)
    {
        canvas.Children.Clear();
        if(values.Length<2 || canvas.ActualWidth<10 || canvas.ActualHeight<4)return;
        int start=Math.Max(0,values.Length-120);
        double width=canvas.ActualWidth,height=canvas.ActualHeight;
        Polyline? segment=null;
        for(int i=start;i<values.Length;i++)
        {
            var value=values[i];
            if(!value.HasValue || double.IsNaN(value.Value) || double.IsInfinity(value.Value))
            {
                segment=null;
                continue;
            }
            segment??=new Polyline{Stroke=brush,StrokeThickness=1.5,Opacity=.85};
            double x=(i-start)/(double)Math.Max(1,values.Length-start-1)*width;
            double y=height-Math.Clamp(value.Value,0,100)/100d*height;
            segment.Points.Add(new Point(x,y));
            if(!canvas.Children.Contains(segment))canvas.Children.Add(segment);
        }
    }
    private bool IsGameRunning() { string[] names={"cs2","rdr2","GTA5","Cyberpunk2077","witcher3","VALORANT-Win64-Shipping","FortniteClient-Win64-Shipping"}; try{return Process.GetProcesses().Any(p=>names.Contains(p.ProcessName,StringComparer.OrdinalIgnoreCase));}catch{return false;} }
    private void AutoStart_Changed(object s,RoutedEventArgs e) { if(_changing)return; try { using var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run",true); if(key is null)return; if(AutoStartCheck.IsChecked==true) key.SetValue("PCMonitorLite",$"\"{Environment.ProcessPath}\""); else key.DeleteValue("PCMonitorLite",false); } catch(Exception ex){StatusText.Text="Не удалось изменить автозапуск: "+ex.Message;} }
    private bool IsAutoStartEnabled(){try{using var k=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");return k?.GetValue("PCMonitorLite") is not null;}catch{return false;}}
    private void Opacity_Changed(object s,RoutedPropertyChangedEventArgs<double> e){_overlay?.SetOpacity(e.NewValue/100d);}
    private void Capture_Changed(object s,RoutedEventArgs e){ _overlay?.SetCaptureExclusion(HideCaptureCheck.IsChecked==true); }
    private static IEnumerable<(HardwareType Type,ISensor Sensor)> EnumerateSensors(IEnumerable<IHardware> list){foreach(var hw in list){foreach(var s in hw.Sensors)yield return(hw.HardwareType,s);foreach(var sub in EnumerateSensors(hw.SubHardware))yield return sub;}}
    private static float? Find(List<(HardwareType Type,ISensor Sensor)> s,HardwareType t,SensorType st,string? name=null){var a=s.Where(x=>x.Type==t&&x.Sensor.SensorType==st&&x.Sensor.Value.HasValue).ToList();if(name!=null){var m=a.FirstOrDefault(x=>x.Sensor.Name.Equals(name,StringComparison.OrdinalIgnoreCase));if(m.Sensor!=null)return m.Sensor.Value;}return a.FirstOrDefault().Sensor?.Value;}
    private static string Fmt(float? x)=>x.HasValue?$"{x:0}%":"Н/Д"; private static string FmtTemp(float? x)=>x.HasValue?$"{x:0}°C":"Н/Д"; private static string FmtClock(float? x)=>x.HasValue?$"{x/1000:0.00} GHz":"Н/Д"; private static string FmtPower(float? x)=>x.HasValue?$"{x:0.0} W":"Н/Д"; private static string FmtData(float? x)=>x.HasValue?$"{x:0.0} GB":"Н/Д";
    protected override void OnClosed(EventArgs e){_timer.Stop();_processTimer.Stop();var h=new WindowInteropHelper(this).Handle;if(h!=IntPtr.Zero)UnregisterHotKey(h,HotkeyId);_source?.RemoveHook(WndProc);_computer.Close();_overlay?.Close();base.OnClosed(e);}
    private sealed record ProcRow(string Name,string Cpu);
}
internal sealed class UpdateVisitor:IVisitor { public void VisitComputer(IComputer c)=>c.Traverse(this); public void VisitHardware(IHardware h){h.Update();foreach(var s in h.SubHardware)s.Accept(this);} public void VisitSensor(ISensor s){} public void VisitParameter(IParameter p){} }