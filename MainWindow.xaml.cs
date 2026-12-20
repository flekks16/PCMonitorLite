using System.Diagnostics;
using System.ComponentModel;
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
    private readonly Queue<HistorySample> _history = new();
    private readonly HistoryStore _historyStore = new();
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private bool _shutdownStarted;
    private bool _shutdownComplete;
    private Task _historyInitializationTask = Task.CompletedTask;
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
        // Microsoft.Data.Sqlite performs synchronous work even through its async API; keep it off the UI thread.
        _historyInitializationTask = Task.Run(InitializeHistoryAsync);
        try { _computer.Open(); StatusText.Text="Датчики и системная телеметрия запущены."; }
        catch(Exception ex) { StatusText.Text="Ошибка инициализации датчиков: "+ex.Message; }
        SourceInitialized += (_,_) => { var h=new WindowInteropHelper(this).Handle; _source=HwndSource.FromHwnd(h); _source?.AddHook(WndProc); if(!RegisterHotKey(h,HotkeyId,ModNoRepeat,VkF10)) StatusText.Text="F10 занята другой программой; используйте кнопку оверлея."; };
        _timer.Tick += (_,_) => UpdateReadings(); _timer.Start(); _processTimer.Tick += (_,_)=>UpdateProcesses(); _processTimer.Start();
        UpdateReadings(); UpdateProcesses();
    }
    private void Window_Loaded(object sender,RoutedEventArgs e) { AutoStartCheck.IsChecked=IsAutoStartEnabled(); }
    private IntPtr WndProc(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp,ref bool handled) { if(msg==WmHotkey && wp.ToInt32()==HotkeyId) { ToggleOverlay(); handled=true; } return IntPtr.Zero; }
    private void RefreshButton_Click(object s,RoutedEventArgs e)=>UpdateReadings();
    private void OverlayButton_Click(object s,RoutedEventArgs e)=>ToggleOverlay();

    private void SensorDiagnosticsButton_Click(object s, RoutedEventArgs e)
    {
        try
        {
            var updater = new UpdateVisitor();
            _computer.Accept(updater);
            var lines = new List<string>
            {
                "PC Monitor Lite — sensor diagnostics",
                $"Created UTC: {DateTime.UtcNow:O}",
                $"Machine: {Environment.MachineName}",
                $"OS: {Environment.OSVersion}",
                $"Processor count: {Environment.ProcessorCount}",
                "",
                "Format: Hardware path | Hardware type | Sensor type | Sensor name | Identifier | Value | Min | Max",
                ""
            };

            foreach (var item in EnumerateSensorsDetailed(_computer.Hardware))
            {
                string value = item.Sensor.Value?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
                string min = item.Sensor.Min?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
                string max = item.Sensor.Max?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
                lines.Add($"{item.HardwarePath} | {item.Type} | {item.Sensor.SensorType} | {item.Sensor.Name} | {item.Sensor.Identifier} | {value} | {min} | {max}");
            }

            foreach (var error in updater.UpdateErrors)
                lines.Add($"UPDATE ERROR | {error.Key.HardwareType} | {error.Key.Name} | {error.Value.GetType().Name}: {error.Value.Message}");

            string folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitorLite");
            Directory.CreateDirectory(folder);
            string path = System.IO.Path.Combine(folder, $"sensor-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllLines(path, lines);
            StatusText.Text = $"Диагностика датчиков сохранена: {path}";
            MessageBox.Show($"Отчёт со списком датчиков сохранён. Пришлите этот файл для анализа:\n{path}",
                "PC Monitor Lite", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось создать отчёт датчиков: " + ex.Message;
            MessageBox.Show(StatusText.Text, "PC Monitor Lite", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    private void ToggleOverlay() { if(_overlay?.IsVisible==true) { _overlay.Hide(); OverlayButton.Content="Оверлей · F10"; return; } if(_overlay is null) { _overlay=new OverlayWindow(); _overlay.Closed+=(_,_)=>{_overlay=null;OverlayButton.Content="Оверлей · F10";}; } _overlay.SetOpacity(OpacitySlider.Value/100d); _overlay.SetCaptureExclusion(HideCaptureCheck.IsChecked==true); _overlay.Show(); OverlayButton.Content="Скрыть · F10"; }

    private void UpdateReadings()
    {
        try {
            var updater = new UpdateVisitor();
            _computer.Accept(updater);
            var sensors=EnumerateSensors(_computer.Hardware).ToList();
            bool cpuUpdateFailed = HasUpdateError(updater.UpdateErrors, HardwareType.Cpu);
            bool nvidiaUpdateFailed = HasUpdateError(updater.UpdateErrors, HardwareType.GpuNvidia);
            bool amdUpdateFailed = HasUpdateError(updater.UpdateErrors, HardwareType.GpuAmd);
            bool hasNvidia = sensors.Any(x => x.Type == HardwareType.GpuNvidia) || nvidiaUpdateFailed;
            bool gpuUpdateFailed = hasNvidia ? nvidiaUpdateFailed : amdUpdateFailed;
            float? cpuT=FindNamed(sensors,updater.UpdateErrors,HardwareType.Cpu,SensorType.Temperature,"CPU Package","Core Max","CPU Core #1");
            float? cpuL=FindNamed(sensors,updater.UpdateErrors,HardwareType.Cpu,SensorType.Load,"CPU Total");
            float? cpuF=FindNamed(sensors,updater.UpdateErrors,HardwareType.Cpu,SensorType.Clock,"CPU Core #1","Core #1");
            float? cpuP=FindNamed(sensors,updater.UpdateErrors,HardwareType.Cpu,SensorType.Power,"CPU Package");
            float? gpuT=FindNamed(sensors,updater.UpdateErrors,HardwareType.GpuNvidia,SensorType.Temperature,"GPU Core","GPU Temperature");
            float? gpuL=FindNamed(sensors,updater.UpdateErrors,HardwareType.GpuNvidia,SensorType.Load,"GPU Core");
            float? gpuF=FindNamed(sensors,updater.UpdateErrors,HardwareType.GpuNvidia,SensorType.Clock,"GPU Core");
            float? gpuP=FindNamed(sensors,updater.UpdateErrors,HardwareType.GpuNvidia,SensorType.Power,"GPU Power","GPU Package");
            if (!nvidiaUpdateFailed && gpuT is null) gpuT=FindNamed(sensors,updater.UpdateErrors,HardwareType.GpuAmd,SensorType.Temperature,"GPU Core","GPU Temperature");
            if (!nvidiaUpdateFailed && gpuL is null) gpuL=FindNamed(sensors,updater.UpdateErrors,HardwareType.GpuAmd,SensorType.Load,"GPU Core");
            if (!nvidiaUpdateFailed && gpuF is null) gpuF=FindNamed(sensors,updater.UpdateErrors,HardwareType.GpuAmd,SensorType.Clock,"GPU Core");
            if (!nvidiaUpdateFailed && gpuP is null) gpuP=FindNamed(sensors,updater.UpdateErrors,HardwareType.GpuAmd,SensorType.Power,"GPU Power","GPU Package");
            var vramSensor=FindSensor(sensors,updater.UpdateErrors,HardwareType.GpuNvidia,SensorType.SmallData,"GPU Memory Used")??FindSensor(sensors,updater.UpdateErrors,HardwareType.GpuNvidia,SensorType.Data,"GPU Memory Used");
            var vramTotalSensor=FindSensor(sensors,updater.UpdateErrors,HardwareType.GpuNvidia,SensorType.SmallData,"GPU Memory Total")??FindSensor(sensors,updater.UpdateErrors,HardwareType.GpuNvidia,SensorType.Data,"GPU Memory Total");
            // Keep every Intel metric scoped to one adapter. Shared memory is not dedicated VRAM or total system RAM.
            // Never substitute Video Decode, Copy, or Video Processing for the D3D 3D engine.
            IHardware? intelAdapter = SelectIntelGpuAdapter(sensors);
            string intelLoadStatus = GetSensorStatus(sensors, intelAdapter, updater.UpdateErrors,
                "D3D 3D", FmtLoad, SensorType.Load);
            string intelPowerStatus = GetSensorStatus(sensors, intelAdapter, updater.UpdateErrors,
                "GPU Power", FmtPowerPrecise, SensorType.Power);
            string intelSharedUsedStatus = GetSensorStatus(sensors, intelAdapter, updater.UpdateErrors,
                "D3D Shared Memory Used", FmtMemoryValue, SensorType.SmallData, SensorType.Data);
            string intelSharedBudgetStatus = GetSensorStatus(sensors, intelAdapter, updater.UpdateErrors,
                "D3D Shared Memory Total", FmtMemoryValue, SensorType.SmallData, SensorType.Data);
            string intelTemperatureStatus = GetSensorStatus(sensors, intelAdapter, updater.UpdateErrors,
                null, FmtTemperature, SensorType.Temperature);
            string intelClockStatus = GetSensorStatus(sensors, intelAdapter, updater.UpdateErrors,
                null, FmtClockValue, SensorType.Clock);
            bool storageUpdateFailed = HasUpdateError(updater.UpdateErrors, HardwareType.Storage);
            float? diskT=FindFirstValid(sensors,updater.UpdateErrors,HardwareType.Storage,SensorType.Temperature);
            var mem=new MEMORYSTATUSEX(); bool memoryRead=GlobalMemoryStatusEx(mem); double total=memoryRead?mem.ullTotalPhys/1073741824d:0, free=memoryRead?mem.ullAvailPhys/1073741824d:0, used=memoryRead?Math.Max(0,total-free):0;
            CpuTemp.Text=cpuUpdateFailed?"ошибка обновления":FmtTemp(cpuT);
            CpuDetails.Text=cpuUpdateFailed?"Ошибка обновления устройства":$"Загрузка {Fmt(cpuL)} · Частота {FmtClock(cpuF)}";
            GpuTemp.Text=gpuUpdateFailed?"ошибка обновления":FmtTemp(gpuT);
            GpuDetails.Text=gpuUpdateFailed?"Ошибка обновления устройства":$"Загрузка {Fmt(gpuL)} · Частота {FmtClock(gpuF)}";
            IntelGpuLoad.Text = IsIntelSensorValueAvailable(sensors, intelAdapter, updater.UpdateErrors, "D3D 3D", SensorType.Load) ? intelLoadStatus : "Н/Д";
            IntelGpuDetails.Text = $"Адаптер: {intelAdapter?.Name ?? "не найден"} · 3D Load: {intelLoadStatus}"
                + $"\nМощность: {intelPowerStatus} · Shared Memory Used: {intelSharedUsedStatus} / Budget: {intelSharedBudgetStatus}"
                + $"\nТемпература: {intelTemperatureStatus} · Частота: {intelClockStatus}";
            VramUsed.Text=nvidiaUpdateFailed?"ошибка обновления":FmtMemorySensor(vramSensor);
            VramDetails.Text=nvidiaUpdateFailed?"Ошибка обновления устройства":vramTotalSensor is not null?$"из {FmtMemorySensor(vramTotalSensor)}":"Датчик видеопамяти";
            RamUsed.Text=memoryRead?$"{used:0.0} / {total:0.0} GiB":"Н/Д"; RamPercent.Text=memoryRead?$"Использование {used/Math.Max(total,1)*100:0}%":"Память недоступна";
            DiskTemp.Text=storageUpdateFailed?"ошибка обновления":FmtTemp(diskT); var drive=DriveInfo.GetDrives().FirstOrDefault(d=>d.IsReady&&d.DriveType==DriveType.Fixed); DiskInfo.Text=drive is null?"Заполнение диска Н/Д":$"{drive.Name} · свободно {drive.AvailableFreeSpace/1073741824d:0} GiB из {drive.TotalSize/1073741824d:0} GiB";
            UpdateNetwork();
            var fans=sensors.Where(x=>x.Sensor.SensorType==SensorType.Fan&&IsSensorHardwareCurrent(x,updater.UpdateErrors)&&x.Sensor.Value.HasValue).Select(x=>$"{x.Sensor.Name}: {x.Sensor.Value:0} RPM").ToList(); FanInfo.Text=fans.Count>0?string.Join(" · ",fans.Take(3)):"Обороты: датчик не предоставлен";
            PowerInfo.Text=$"Мощность CPU {(cpuUpdateFailed?"ошибка обновления":FmtPower(cpuP))} · GPU {(gpuUpdateFailed?"ошибка обновления":FmtPower(gpuP))}";
            var throttle=sensors.Any(x=>IsSensorHardwareCurrent(x,updater.UpdateErrors)&&x.Sensor.SensorType==SensorType.Control&&x.Sensor.Name.Contains("thrott",StringComparison.OrdinalIgnoreCase)&&x.Sensor.Value>0); ThrottleInfo.Text=throttle?"Обнаружен активный индикатор ограничения": "Троттлинг: отдельный датчик не предоставлен";
            var historySample = new HistorySample(
                DateTime.UtcNow,
                cpuL.HasValue && float.IsFinite(cpuL.Value) ? cpuL.Value : null,
                gpuL.HasValue && float.IsFinite(gpuL.Value) ? gpuL.Value : null,
                _sessionId);
            _history.Enqueue(historySample);
            _historyStore.Enqueue(historySample);
            while (_history.Count > 0 && _history.Peek().TimestampUtc < DateTime.UtcNow.AddMinutes(-15))
                _history.Dequeue();
            DrawHistory();
            _overlay?.SetValues(FmtTemp(cpuT),Fmt(cpuL),FmtTemp(gpuT),Fmt(gpuL),memoryRead?$"{used:0.0}G":"Н/Д",FmtMemorySensor(vramSensor));
            if(GameOnlyCheck.IsChecked==true && _overlay?.IsVisible==true && !IsGameRunning()) _overlay.Hide();
            if(GameOnlyCheck.IsChecked==true && _overlay is not null && !_overlay.IsVisible && IsGameRunning()) _overlay.Show();
            StatusText.Text=$"{DateTime.Now:HH:mm:ss} · опрос 1 сек · F10 оверлей · значения Н/Д означают отсутствие доступного датчика · {_historyStore.StatusMessage}";
        } catch(Exception ex) { StatusText.Text="Ошибка телеметрии: "+ex.Message; }
    }
    private async void UpdateNetwork() { try { long rx=0,tx=0; foreach(var n in NetworkInterface.GetAllNetworkInterfaces()) { if(n.OperationalStatus!=OperationalStatus.Up||n.NetworkInterfaceType==NetworkInterfaceType.Loopback)continue; var st=n.GetIPv4Statistics(); rx+=st.BytesReceived; tx+=st.BytesSent; } var now=DateTime.UtcNow; double sec=Math.Max((now-_lastNet).TotalSeconds,.1); if(_netPrimed) { NetDown.Text=$"↓ {Math.Max(0,rx-_lastRecv)/sec/1024:0} KB/s"; NetUp.Text=$"↑ {Math.Max(0,tx-_lastSent)/sec/1024:0} KB/s"; } _lastRecv=rx;_lastSent=tx;_lastNet=now;_netPrimed=true; if(!_pingPending && (now-_lastPing).TotalSeconds>=5) { _pingPending=true; _lastPing=now; try { using var ping=new Ping(); var reply=await ping.SendPingAsync("1.1.1.1",500); PingText.Text=reply.Status==IPStatus.Success?(reply.RoundtripTime==0?"Ping <1 ms":$"Ping {reply.RoundtripTime} ms"):"Ping недоступен"; } catch { PingText.Text="Ping недоступен"; } finally { _pingPending=false; } } } catch { PingText.Text="Ping недоступен"; } }
    private void UpdateProcesses()
    {
        Process[]? processes = null;
        try
        {
            var now = DateTime.UtcNow;
            double sec = Math.Max((now - _lastProc).TotalSeconds, .1);
            processes = Process.GetProcesses();
            var current = new Dictionary<int, TimeSpan>();
            var list = new List<ProcRow>();

            foreach (var process in processes)
            {
                try
                {
                    var totalCpu = process.TotalProcessorTime;
                    double cpu = 0;
                    if (_procCpu.TryGetValue(process.Id, out var previousCpu))
                        cpu = (totalCpu - previousCpu).TotalMilliseconds / sec / Environment.ProcessorCount;
                    current[process.Id] = totalCpu;
                    if (cpu > .15)
                        list.Add(new ProcRow(process.ProcessName, $"CPU {cpu:0.0}%"));
                }
                catch
                {
                    // A process may exit or become inaccessible while being sampled.
                }
            }

            _procCpu.Clear();
            foreach (var item in current)
                _procCpu[item.Key] = item.Value;
            _lastProc = now;
            ProcessList.ItemsSource = list
                .OrderByDescending(x => double.TryParse(x.Cpu.Replace("CPU ", "").Replace("%", ""), out var value) ? value : 0)
                .Take(6)
                .ToList();
        }
        catch
        {
            // Keep the UI responsive if process enumeration fails.
        }
        finally
        {
            if (processes is not null)
            {
                foreach (var process in processes)
                {
                    try { process.Dispose(); }
                    catch { /* Continue releasing the remaining process handles. */ }
                }
            }
        }
    }
    private async Task InitializeHistoryAsync()
    {
        try
        {
            var restored = await _historyStore.InitializeAsync();
            await Dispatcher.InvokeAsync(() =>
            {
                var currentSamples = _history.ToArray();
                _history.Clear();
                foreach (var sample in restored.Concat(currentSamples).OrderBy(sample => sample.TimestampUtc))
                    _history.Enqueue(sample);
                while (_history.Count > 0 && _history.Peek().TimestampUtc < DateTime.UtcNow.AddMinutes(-15))
                    _history.Dequeue();
                DrawHistory();
            });
        }
        catch (Exception ex)
        {
            _historyStore.Disable("История отключена; мониторинг продолжен без сохранения: " + ex.Message);
            await Dispatcher.InvokeAsync(() =>
                StatusText.Text = _historyStore.StatusMessage);
        }
    }

    private void DrawHistory()
    {
        HistoryCanvas.Children.Clear();
        var cutoff = DateTime.UtcNow.AddMinutes(-15);
        var data = _history.Where(sample => sample.TimestampUtc >= cutoff).ToArray();
        if (data.Length < 2 || HistoryCanvas.ActualWidth < 10)
            return;
        double width = HistoryCanvas.ActualWidth;
        double height = HistoryCanvas.ActualHeight;
        AddLine(data.Select(sample => (sample.TimestampUtc, sample.CpuLoad ?? double.NaN, sample.SessionId)).ToArray(),
            cutoff, width, height, Brushes.DeepSkyBlue);
        AddLine(data.Select(sample => (sample.TimestampUtc, sample.GpuLoad ?? double.NaN, sample.SessionId)).ToArray(),
            cutoff, width, height, Brushes.MediumSpringGreen);
        HistoryCaption.Text = "CPU / GPU · последние 15 мин";
    }

    private void AddLine((DateTime Time, double Value, string SessionId)[] samples,
        DateTime cutoff, double width, double height, Brush brush)
    {
        Polyline line = NewHistoryLine(brush);
        (DateTime Time, string SessionId)? previous = null;
        const double maxGapSeconds = 3;
        foreach (var sample in samples)
        {
            bool gap = previous.HasValue &&
                (sample.SessionId != previous.Value.SessionId ||
                 (sample.Time - previous.Value.Time).TotalSeconds > maxGapSeconds);
            if (!double.IsFinite(sample.Value) || gap)
            {
                if (line.Points.Count > 1)
                    HistoryCanvas.Children.Add(line);
                line = NewHistoryLine(brush);
                if (!double.IsFinite(sample.Value))
                {
                    previous = null;
                    continue;
                }
            }
            double elapsed = (sample.Time - cutoff).TotalSeconds;
            double x = Math.Clamp(elapsed / 900d, 0, 1) * width;
            double y = height - Math.Clamp(sample.Value, 0, 100) / 100 * height;
            line.Points.Add(new Point(x, y));
            previous = (sample.Time, sample.SessionId);
        }
        if (line.Points.Count > 1)
            HistoryCanvas.Children.Add(line);
    }

    private static Polyline NewHistoryLine(Brush brush) =>
        new() { Stroke = brush, StrokeThickness = 1.6, Opacity = .9 };

    private bool IsGameRunning()
    {
        string[] names = { "cs2", "rdr2", "GTA5", "Cyberpunk2077", "witcher3", "VALORANT-Win64-Shipping", "FortniteClient-Win64-Shipping" };
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return false; }

        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (names.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase))
                        return true;
                }
                catch
                {
                    // The process may exit or become inaccessible during enumeration.
                }
            }
            return false;
        }
        finally
        {
            foreach (var process in processes)
            {
                try { process.Dispose(); }
                catch { /* Continue disposing the remaining process handles. */ }
            }
        }
    }
    private void AutoStart_Changed(object s,RoutedEventArgs e) { if(_changing)return; try { using var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run",true); if(key is null)return; if(AutoStartCheck.IsChecked==true) key.SetValue("PCMonitorLite",$"\"{Environment.ProcessPath}\""); else key.DeleteValue("PCMonitorLite",false); } catch(Exception ex){StatusText.Text="Не удалось изменить автозапуск: "+ex.Message;} }
    private bool IsAutoStartEnabled(){try{using var k=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");return k?.GetValue("PCMonitorLite") is not null;}catch{return false;}}
    private void Opacity_Changed(object s,RoutedPropertyChangedEventArgs<double> e){_overlay?.SetOpacity(e.NewValue/100d);}
    private void Capture_Changed(object s,RoutedEventArgs e){ _overlay?.SetCaptureExclusion(HideCaptureCheck.IsChecked==true); }
    private static IEnumerable<SensorEntry> EnumerateSensors(
        IEnumerable<IHardware> list, IHardware? gpuAdapter = null, string parentPath = "",
        IReadOnlyList<IHardware>? hardwareChain = null)
    {
        foreach (var hw in list)
        {
            string path = string.IsNullOrEmpty(parentPath) ? hw.Name : $"{parentPath} / {hw.Name}";
            IHardware? adapter = gpuAdapter ?? (IsGpuHardware(hw.HardwareType) ? hw : null);
            var currentChain = hardwareChain is null
                ? new[] { hw }
                : hardwareChain.Append(hw).ToArray();
            foreach (var sensor in hw.Sensors)
                yield return new SensorEntry(hw, hw.HardwareType, sensor, adapter, path, currentChain);
            foreach (var child in EnumerateSensors(hw.SubHardware, adapter, path, currentChain))
                yield return child;
        }
    }

    private static bool IsGpuHardware(HardwareType type) =>
        type is HardwareType.GpuIntel or HardwareType.GpuNvidia or HardwareType.GpuAmd;

    private static IEnumerable<(string HardwarePath, HardwareType Type, ISensor Sensor)> EnumerateSensorsDetailed(
        IEnumerable<IHardware> hardware, string parentPath = "")
    {
        foreach (var item in hardware)
        {
            string path = string.IsNullOrEmpty(parentPath) ? item.Name : $"{parentPath} / {item.Name}";
            foreach (var sensor in item.Sensors)
                yield return (path, item.HardwareType, sensor);
            foreach (var child in EnumerateSensorsDetailed(item.SubHardware, path))
                yield return child;
        }
    }
    private static bool IsSensorHardwareCurrent(
        SensorEntry entry, IReadOnlyDictionary<IHardware, Exception> updateErrors) =>
        entry.HardwareChain.All(hardware => !updateErrors.ContainsKey(hardware));

    private static bool HasUpdateError(
        IReadOnlyDictionary<IHardware, Exception> updateErrors, params HardwareType[] types) =>
        updateErrors.Keys.Any(hardware => types.Contains(hardware.HardwareType));

    private static float? FindNamed(
        List<SensorEntry> sensors, IReadOnlyDictionary<IHardware, Exception> updateErrors,
        HardwareType type, SensorType sensorType, params string[] names)
    {
        foreach (var name in names)
        {
            var match = sensors.FirstOrDefault(x => x.Type == type &&
                IsSensorHardwareCurrent(x, updateErrors) &&
                x.Sensor.SensorType == sensorType &&
                x.Sensor.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                x.Sensor.Value.HasValue && float.IsFinite(x.Sensor.Value.Value));
            if (match is not null)
                return match.Sensor.Value;
        }
        return null;
    }

    private static float? FindFirstValid(
        List<SensorEntry> sensors, IReadOnlyDictionary<IHardware, Exception> updateErrors,
        HardwareType type, SensorType sensorType)
    {
        var match = sensors.FirstOrDefault(x => x.Type == type &&
            IsSensorHardwareCurrent(x, updateErrors) &&
            x.Sensor.SensorType == sensorType &&
            x.Sensor.Value.HasValue && float.IsFinite(x.Sensor.Value.Value));
        return match?.Sensor.Value;
    }

    private static ISensor? FindSensor(
        List<SensorEntry> sensors, IReadOnlyDictionary<IHardware, Exception> updateErrors,
        HardwareType type, SensorType sensorType, string name) =>
        sensors.FirstOrDefault(x => x.Type == type &&
            IsSensorHardwareCurrent(x, updateErrors) &&
            x.Sensor.SensorType == sensorType &&
            x.Sensor.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            x.Sensor.Value.HasValue && float.IsFinite(x.Sensor.Value.Value) && x.Sensor.Value.Value >= 0)?.Sensor;

    private static IHardware? SelectIntelGpuAdapter(List<SensorEntry> sensors)
    {
        var adapters = sensors.Where(x => x.GpuAdapter?.HardwareType == HardwareType.GpuIntel)
            .Select(x => x.GpuAdapter!)
            .Distinct<IHardware>(ReferenceEqualityComparer.Instance)
            .ToList();

        return adapters.FirstOrDefault(adapter => sensors.Any(x =>
            ReferenceEquals(x.GpuAdapter, adapter) &&
            x.Sensor.SensorType == SensorType.Load &&
            x.Sensor.Name.Equals("D3D 3D", StringComparison.OrdinalIgnoreCase)))
            ?? adapters.FirstOrDefault();
    }

    private static bool IsIntelSensorValueAvailable(
        List<SensorEntry> sensors, IHardware? adapter,
        IReadOnlyDictionary<IHardware, Exception> updateErrors, string name, SensorType type) =>
        adapter is not null && !updateErrors.ContainsKey(adapter) && sensors.Any(x =>
            ReferenceEquals(x.GpuAdapter, adapter) &&
            IsSensorHardwareCurrent(x, updateErrors) &&
            x.Sensor.SensorType == type &&
            x.Sensor.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            x.Sensor.Value.HasValue && float.IsFinite(x.Sensor.Value.Value));

    private static string GetSensorStatus(
        List<SensorEntry> sensors,
        IHardware? adapter,
        IReadOnlyDictionary<IHardware, Exception> updateErrors,
        string? sensorName,
        Func<float, SensorType, string> format,
        params SensorType[] sensorTypes)
    {
        if (adapter is null)
            return "адаптер не найден";

        var matches = sensors.Where(x =>
            ReferenceEquals(x.GpuAdapter, adapter) &&
            sensorTypes.Contains(x.Sensor.SensorType) &&
            (sensorName is null || x.Sensor.Name.Equals(sensorName, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        bool adapterUpdateFailed = updateErrors.ContainsKey(adapter);
        var valid = matches.FirstOrDefault(x =>
            !adapterUpdateFailed &&
            IsSensorHardwareCurrent(x, updateErrors) &&
            x.Sensor.Value.HasValue && float.IsFinite(x.Sensor.Value.Value) && x.Sensor.Value.Value >= 0);
        if (valid is not null)
            return format(valid.Sensor.Value!.Value, valid.Sensor.SensorType);

        if (adapterUpdateFailed || matches.Any(x => !IsSensorHardwareCurrent(x, updateErrors)))
            return "ошибка обновления устройства";
        if (matches.Count == 0)
            return "датчик не предоставлен";
        return "нет текущих данных";
    }

    private static string FmtLoad(float value, SensorType type) => $"{value:0}%";
    private static string FmtTemperature(float value, SensorType type) => $"{value:0} °C";
    private static string FmtClockValue(float value, SensorType type) => $"{value / 1000:0.00} GHz";
    private static string FmtPowerPrecise(float value, SensorType type) => $"{value:0.00} W";
    private static string FmtMemoryValue(float value, SensorType type) =>
        type == SensorType.SmallData ? $"{value:0.0} MB" : $"{value:0.00} GB";
    private static string FmtMemorySensor(ISensor? sensor)
    {
        if (sensor?.Value is not float value || !float.IsFinite(value) || value < 0)
            return "Н/Д";
        return sensor.SensorType == SensorType.SmallData ? $"{value:0} MB" : $"{value:0.00} GB";
    }
    private static string Fmt(float? x)=>x.HasValue&&float.IsFinite(x.Value)?$"{x:0}%":"Н/Д"; private static string FmtTemp(float? x)=>x.HasValue&&float.IsFinite(x.Value)?$"{x:0}°C":"Н/Д"; private static string FmtClock(float? x)=>x.HasValue&&float.IsFinite(x.Value)?$"{x/1000:0.00} GHz":"Н/Д"; private static string FmtPower(float? x)=>x.HasValue&&float.IsFinite(x.Value)?$"{x:0.0} W":"Н/Д";
    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_shutdownComplete)
        {
            e.Cancel = true;
            if (_shutdownStarted) return;
            _shutdownStarted = true;
            _timer.Stop();
            _processTimer.Stop();
            try
            {
                await _historyInitializationTask;
                await _historyStore.DisposeAsync();
            }
            catch (Exception ex) { StatusText.Text = "Ошибка сохранения истории при закрытии: " + ex.Message; }
            _shutdownComplete = true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
            return;
        }
        var h = new WindowInteropHelper(this).Handle;
        if (h != IntPtr.Zero) UnregisterHotKey(h, HotkeyId);
        _source?.RemoveHook(WndProc);
        _computer.Close();
        _overlay?.Close();
        base.OnClosing(e);
    }
    private sealed record SensorEntry(
        IHardware Hardware, HardwareType Type, ISensor Sensor, IHardware? GpuAdapter,
        string HardwarePath, IReadOnlyList<IHardware> HardwareChain);
    private sealed record ProcRow(string Name,string Cpu);
}
internal sealed class UpdateVisitor : IVisitor
{
    public Dictionary<IHardware, Exception> UpdateErrors { get; } = new(ReferenceEqualityComparer.Instance);

    public void VisitComputer(IComputer computer)
    {
        foreach (var hardware in computer.Hardware)
            UpdateHardwareTree(hardware, null);
    }

    public void VisitHardware(IHardware hardware) => UpdateHardwareTree(hardware, null);
    public void VisitSensor(ISensor sensor) { }
    public void VisitParameter(IParameter parameter) { }

    private void UpdateHardwareTree(IHardware hardware, IHardware? gpuAdapter)
    {
        IHardware? currentAdapter = gpuAdapter ?? (hardware.HardwareType is HardwareType.GpuIntel or HardwareType.GpuNvidia or HardwareType.GpuAmd ? hardware : null);
        try
        {
            hardware.Update();
        }
        catch (Exception ex)
        {
            UpdateErrors[hardware] = ex;
        }

        foreach (var child in hardware.SubHardware)
            UpdateHardwareTree(child, currentAdapter);
    }
}