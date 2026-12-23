using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using LibreHardwareMonitor.Hardware;
using PCMonitorLite.Telemetry;
using PCMonitorLite.Hardware;

namespace PCMonitorLite;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0x50434D; private const uint ModNoRepeat = 0x4000; private const uint VkF10 = 0x79; private const int WmHotkey = 0x0312;
    private readonly HardwareMonitorService _hardwareMonitor=new();
    private readonly DispatcherTimer _timer = new() { Interval=TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _processTimer = new() { Interval=TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _historyRefreshTimer = new() { Interval=TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _retentionTimer = new() { Interval=TimeSpan.FromHours(1) };
    private readonly DispatcherTimer _telemetryRetryTimer = new() { Interval=TimeSpan.FromSeconds(30) };
    private Task? _retentionCleanupTask;
    private Task? _historyRefreshTask;
    private Task? _telemetryRecoveryTask;
    private readonly CancellationTokenSource _shutdownCancellation = new();
    private readonly CancellationTokenSource _telemetryInitializationCancellation = new();
    private bool _historyRefreshRunning;
    private string? _cpuLoadMetricId, _gpuLoadMetricId;
    private IReadOnlyList<TelemetrySample> _cachedCpuHistorySamples=Array.Empty<TelemetrySample>();
    private IReadOnlyList<TelemetrySample> _cachedGpuHistorySamples=Array.Empty<TelemetrySample>();
    private DateTimeOffset _cachedHistoryFromUtc, _cachedHistoryToUtc;
    private bool _hasCachedPersistentHistory;
    private float? _lastCpuRingTemperature, _lastGpuRingTemperature;
    private bool _retentionCleanupRunning;
    private bool _telemetryRecoveryRunning;
    private readonly Queue<(DateTime Time,double? Cpu,double? Gpu,double? CpuTemp,double? GpuTemp)> _history = new();
    private readonly Dictionary<int,TimeSpan> _procCpu = new(); private DateTime _lastProc=DateTime.UtcNow;
    private long _lastRecv, _lastSent;
    private DateTime _lastNet=DateTime.UtcNow, _lastPing=DateTime.MinValue, _lastAdapterRefresh=DateTime.MinValue;
    private bool _netPrimed, _pingPending, _networkAdapterInitialized, _networkUpdatePending;
    private Task? _networkPingTask, _networkUpdateTask;
    private int _networkSelectionVersion;
    private bool _processUpdatePending, _gameRunning, _overlayManuallyHidden;
    private bool _systemDriveRefreshPending;
    private DateTime _lastSystemDriveRefresh=DateTime.MinValue;
    private SystemDriveSnapshot? _systemDriveSnapshot;
    private Task? _systemDriveRefreshTask;
    private DateTime? _lastSystemDriveTelemetryObservedAt;
    private DateTimeOffset? _lastHardwareTelemetryObservedAt;
    private DateTimeOffset? _lastUiHardwareSnapshotObservedAt;
    private string? _selectedAdapterId, _activeAdapterId;
    private readonly Queue<(double? Down,double? Up)> _networkHistory=new();
    private const int MaxFanChannels=64;
    private static readonly TimeSpan FanChannelRetention=TimeSpan.FromMinutes(10);
    private readonly Dictionary<string,FanChannelView> _fanChannels=new(StringComparer.Ordinal);
    private readonly Dictionary<string,(string Name,double? Rpm)> _currentFanReadings=new(StringComparer.Ordinal);
    private string _cachedCpuExtraSensors="Дополнительные датчики не предоставлены оборудованием.";
    private string _cachedGpuExtraSensors="Дополнительные датчики не предоставлены оборудованием.";
    private HardwareSensorSnapshot? _cachedDiskTemperatureSource, _cachedWearSensorSource;
    private HardwareSensorSnapshot? _cachedCpuTemperatureSource, _cachedCpuLoadSource, _cachedCpuClockSource, _cachedCpuPowerSource;
    private HardwareSensorSnapshot? _cachedGpuTemperatureSource, _cachedGpuLoadSource, _cachedGpuClockSource, _cachedGpuPowerSource;
    private HardwareSensorSnapshot? _cachedVramUsedSource, _cachedVramTotalSource, _cachedVramSharedUsedSource, _cachedVramSharedTotalSource;
    private readonly Dictionary<string,TelemetryMetricDefinition> _knownSensorMetrics=new(StringComparer.Ordinal);
    private readonly Dictionary<string,TelemetryMetricDefinition> _systemMetricDefinitions=new(StringComparer.Ordinal);
    // Reused on the UI thread; TelemetryWriter copies the batch before returning from TryEnqueueBatch.
    private readonly List<TelemetryWrite> _telemetryBatchBuffer=new(256);
    private readonly HashSet<string> _seenSensorIds=new(StringComparer.Ordinal);
    private SqliteTelemetryStore? _telemetryStore;
    private TelemetryWriter? _telemetryWriter;
    private TelemetrySpool? _telemetrySpool;
    private bool _telemetryStoreReady;
    private Task? _telemetryInitializationTask;
    private string? _telemetryInitializationError;
    private bool _shutdownStarted, _allowClose;
    private double? _currentNetworkDownBytesPerSec, _currentNetworkUpBytesPerSec;
    private DateTime? _currentNetworkObservedAt, _lastNetworkTelemetryObservedAt;
    private HwndSource? _source; private OverlayWindow? _overlay; private bool _changing;
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Auto)]
    private sealed class MEMORYSTATUSEX { public uint dwLength=(uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)); public uint dwMemoryLoad; public ulong ullTotalPhys; public ulong ullAvailPhys; public ulong ullTotalPageFile; public ulong ullAvailPageFile; public ulong ullTotalVirtual; public ulong ullAvailVirtual; public ulong ullAvailExtendedVirtual; }
    [DllImport("kernel32.dll", CharSet=CharSet.Auto, SetLastError=true)] private static extern bool GlobalMemoryStatusEx([In,Out] MEMORYSTATUSEX lpBuffer);
    [DllImport("iphlpapi.dll", SetLastError=true)] private static extern uint GetBestInterface(uint dwDestAddr,out uint pdwBestIfIndex);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool RegisterHotKey(IntPtr hWnd,int id,uint fsModifiers,uint vk);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool UnregisterHotKey(IntPtr hWnd,int id);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll",SetLastError=true)] private static extern uint GetWindowThreadProcessId(IntPtr hWnd,out uint processId);

    public MainWindow()
    {
        InitializeComponent();
        _hardwareMonitor.Start();
        StatusText.Text="Аппаратные датчики запускаются в фоновом потоке.";
        SourceInitialized += (_,_) => { var h=new WindowInteropHelper(this).Handle; _source=HwndSource.FromHwnd(h); _source?.AddHook(WndProc); if(!RegisterHotKey(h,HotkeyId,ModNoRepeat,VkF10)) StatusText.Text="F10 занята другой программой; используйте кнопку оверлея."; };
        _timer.Tick += (_,_) => UpdateReadings(); _timer.Start(); _processTimer.Tick += (_,_)=>UpdateProcesses(); _processTimer.Start();
        _retentionTimer.Tick += (_,_) => { if(!_retentionCleanupRunning)_retentionCleanupTask=CleanupTelemetryRetentionAsync(); };
        _telemetryRetryTimer.Tick += (_,_) => { _telemetryRecoveryTask=RetryTelemetryInitializationAsync(); };
        _historyRefreshTimer.Tick += (_,_) => { if(!_historyRefreshRunning)_historyRefreshTask=RefreshPersistentHistoryAsync(); };
        UpdateReadings(); UpdateProcesses();
    }
    private async void Window_Loaded(object sender,RoutedEventArgs e)
    {
        _changing=true;
        try { AutoStartCheck.IsChecked=IsAutoStartEnabled(); }
        finally { _changing=false; }
        UpdateSecondaryCardColumns();
        LoadNetworkAdapterPreference();

        _telemetryInitializationTask=InitializeTelemetryAsync(_telemetryInitializationCancellation.Token);
        await _telemetryInitializationTask;
        if(_shutdownStarted)return;
        ResolveHistoryMetricIdsFromCatalog();
        if(_telemetryStoreReady&&_telemetryStore is not null)
        {
            _retentionTimer.Start();
            _historyRefreshTask=RefreshPersistentHistoryAsync();
            await _historyRefreshTask;
            if(_shutdownStarted)return;
            _historyRefreshTimer.Start();
            if(_telemetrySpool is null)
                _telemetryRetryTimer.Start();
        }
        else
        {
            HistoryCanvas.Children.Clear();
            _hasCachedPersistentHistory=false;
            HistoryCaption.Text="История SQLite недоступна: ожидается восстановление хранилища.";
            StatusText.Text=_telemetryWriter is null
                ?"Сохранение истории недоступно. Повторная попытка через 30 секунд."
                :"SQLite недоступна · новые измерения помещаются в резервный буфер.";
            _telemetryRetryTimer.Start();
        }
    }

    private async Task InitializeTelemetryAsync(CancellationToken cancellationToken = default)
    {
        SqliteTelemetryStore? store=null;
        TelemetrySpool? spool=null;
        try
        {
            string applicationDirectory=System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "flekks");
            string dataDirectory=System.IO.Path.Combine(applicationDirectory,"Data");
            // Directory creation can touch a slow or unavailable disk; never perform it on the WPF dispatcher.
            await Task.Run(()=>Directory.CreateDirectory(dataDirectory),cancellationToken);
            try
            {
                string spoolDirectory=System.IO.Path.Combine(applicationDirectory,"Spool");
                spool=await Task.Run(()=>new TelemetrySpool(spoolDirectory),cancellationToken);
            }
            catch(Exception spoolError)
            {
                Debug.WriteLine("Telemetry disk spool initialization failed: "+spoolError);
                _telemetryInitializationError="Резервный буфер недоступен: "+spoolError.Message;
            }

            string databasePath=System.IO.Path.Combine(dataDirectory,"flekks.db");
            // The store constructor also ensures its parent directory exists, so construct it off the UI thread.
            store=await Task.Run(()=>new SqliteTelemetryStore(databasePath),cancellationToken);
            bool storeReady=false;
            try
            {
                await store.InitializeAsync(cancellationToken);
                storeReady=true;
            }
            catch(Exception databaseError)
            {
                _telemetryInitializationError=databaseError.Message;
                Debug.WriteLine("Primary telemetry database is unavailable; collection will use the disk spool: "+databaseError);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if(storeReady)
            {
                // Keep at least the latest 24 hours of samples; cleanup uses an exclusive cutoff.
                try
                {
                    int deletedSamples=await store.DeleteSamplesBeforeAsync(DateTimeOffset.UtcNow.AddHours(-24), cancellationToken);
                    if(deletedSamples>0)Debug.WriteLine($"Telemetry retention removed {deletedSamples} old samples.");
                }
                catch(Exception retentionError)
                {
                    Debug.WriteLine("Initial telemetry retention cleanup failed: "+retentionError);
                }

                try
                {
                    await RestoreTelemetryMetricDefinitionsAsync(store, cancellationToken);
                }
                catch(Exception catalogError)
                {
                    Debug.WriteLine("Telemetry metric catalog restore failed; live collection will continue: "+catalogError);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var writer=new TelemetryWriter(store,spool:spool);
            _telemetryStore=store;
            _telemetryWriter=writer;
            _telemetrySpool=spool;
            _telemetryStoreReady=storeReady;
            store=null;
            spool=null;

            if(_telemetryStoreReady)
            {
                _telemetryInitializationError=null;
                StatusText.Text="Телеметрия запущена · история сохраняется локально.";
            }
            else
            {
                StatusText.Text=_telemetrySpool is null
                    ?"SQLite недоступна · резервный буфер не создан."
                    :"SQLite недоступна · данные временно сохраняются в резервный буфер.";
            }
        }
        catch(Exception ex)
        {
            _telemetryInitializationError=ex.Message;
            // The local variable still owns the store until it is transferred to the
            // window. Dispose it on every failure path, including cancellation during shutdown.
            if(store is not null)
            {
                try { await store.DisposeAsync(); }
                catch(Exception disposeError) { Debug.WriteLine("Telemetry initialization cleanup failed: "+disposeError); }
            }
            if(!_shutdownStarted)
                StatusText.Text="Сохранение истории недоступно: "+ex.Message;
        }
    }

    private async Task RestoreTelemetryMetricDefinitionsAsync(
        SqliteTelemetryStore store,
        CancellationToken cancellationToken = default)
    {
        // Restore hardware sensor definitions before polling resumes writing.
        // System metrics are emitted independently and must not be reconciled as missing hardware.
        var storedDefinitions=await store.ReadMetricDefinitionsAsync(cancellationToken);
        foreach(var definition in storedDefinitions)
        {
            if(Enum.TryParse<HardwareType>(definition.Component,out var hardwareType)
                &&Enum.IsDefined(hardwareType))
                _knownSensorMetrics[definition.MetricId]=definition;
        }
    }

    private async Task RetryTelemetryInitializationAsync()
    {
        if(_shutdownStarted||_telemetryRecoveryRunning||(_telemetryStoreReady&&_telemetrySpool is not null))return;
        bool storeWasReady=_telemetryStoreReady;
        _telemetryRecoveryRunning=true;
        _telemetryRetryTimer.Stop();
        try
        {
            if(_telemetrySpool is null&&_telemetryWriter is { } writer)
            {
                try
                {
                    string applicationDirectory=System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "flekks");
                    string spoolDirectory=System.IO.Path.Combine(applicationDirectory,"Spool");
                    var recoveredSpool=await Task.Run(
                        ()=>new TelemetrySpool(spoolDirectory),
                        _shutdownCancellation.Token);
                    if(writer.TryAttachSpool(recoveredSpool))
                    {
                        _telemetrySpool=recoveredSpool;
                        Debug.WriteLine("Telemetry disk spool became available and was attached to the running writer.");
                    }
                }
                catch(Exception spoolError)
                {
                    Debug.WriteLine("Telemetry disk spool recovery attempt failed: "+spoolError);
                }
            }

            if(storeWasReady)
            {
                StatusText.Text=_telemetrySpool is null
                    ?"SQLite работает · резервный буфер пока недоступен."
                    :"SQLite работает · резервный буфер подключён.";
                return;
            }

            if(!_telemetryStoreReady)
            {
                StatusText.Text="Повторное подключение к локальной истории телеметрии...";
                if(_telemetryStore is { } existingStore)
                {
                    await existingStore.InitializeAsync(_shutdownCancellation.Token);
                    try
                    {
                        int deletedSamples=await existingStore.DeleteSamplesBeforeAsync(
                            DateTimeOffset.UtcNow.AddHours(-24), _shutdownCancellation.Token);
                        if(deletedSamples>0)
                            Debug.WriteLine($"Telemetry retention removed {deletedSamples} old samples after database recovery.");
                    }
                    catch(Exception retentionError)
                    {
                        // Retention failure must not prevent a recovered database from resuming collection.
                        Debug.WriteLine("Telemetry retention cleanup after database recovery failed: "+retentionError);
                    }
                    await RestoreTelemetryMetricDefinitionsAsync(existingStore, _shutdownCancellation.Token);
                    _telemetryStoreReady=true;
                    _telemetryInitializationError=null;
                }
                else
                {
                    _telemetryInitializationTask=InitializeTelemetryAsync(_telemetryInitializationCancellation.Token);
                    await _telemetryInitializationTask;
                }
            }

            if(_shutdownStarted||!_telemetryStoreReady||_telemetryStore is null)return;
            ResolveHistoryMetricIdsFromCatalog();
            _retentionTimer.Start();
            _historyRefreshTask=RefreshPersistentHistoryAsync();
            await _historyRefreshTask;
            if(_shutdownStarted)return;
            _historyRefreshTimer.Start();
            StatusText.Text=_telemetrySpool is null
                ?"SQLite восстановлена · резервный буфер пока недоступен."
                :"SQLite восстановлена · резервная телеметрия будет перенесена в основную историю.";
        }
        catch(Exception ex)
        {
            Debug.WriteLine("Telemetry recovery attempt failed: "+ex);
            StatusText.Text=_telemetrySpool is null
                ?"SQLite пока недоступна · резервный буфер также недоступен."
                :"SQLite пока недоступна. Данные продолжают накапливаться в резервном буфере.";
        }
        finally
        {
            _telemetryRecoveryRunning=false;
            if(!_shutdownStarted&&(!_telemetryStoreReady||_telemetrySpool is null))
                _telemetryRetryTimer.Start();
        }
    }

    private async Task CleanupTelemetryRetentionAsync()
    {
        if(_retentionCleanupRunning||!_telemetryStoreReady||_telemetryStore is not { } store)return;
        _retentionCleanupRunning=true;
        try
        {
            int deletedSamples=await store.DeleteSamplesBeforeAsync(DateTimeOffset.UtcNow.AddHours(-24), _shutdownCancellation.Token);
            if(deletedSamples>0)Debug.WriteLine($"Telemetry retention removed {deletedSamples} old samples.");
        }
        catch(Exception ex)
        {
            Debug.WriteLine("Scheduled telemetry retention cleanup failed: "+ex);
            if(!_shutdownStarted)StatusText.Text="Очистка старой истории не удалась: "+ex.Message;
        }
        finally
        {
            _retentionCleanupRunning=false;
        }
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
    private OverlayWindow EnsureOverlay() { if(_overlay is null) { _overlay=new OverlayWindow(); _overlay.Closed+=(_,_)=>{_overlay=null;OverlayButton.Content="Оверлей · F10";}; } return _overlay; }
    private void ToggleOverlay()
    {
        if(_overlay?.IsVisible==true)
        {
            _overlay.Hide();
            _overlayManuallyHidden=GameOnlyCheck.IsChecked==true;
            OverlayButton.Content="Оверлей · F10";
            return;
        }

        _overlayManuallyHidden=false;
        var overlay=EnsureOverlay();
        overlay.SetOpacity(OpacitySlider.Value/100d);
        overlay.SetCaptureExclusion(HideCaptureCheck.IsChecked==true);
        overlay.Show();
        OverlayButton.Content="Скрыть · F10";
    }

    private void UpdateReadings()
    {
        RefreshSystemDriveSnapshotIfDue();
        try
        {
            var hardwareSnapshot=_hardwareMonitor.LatestSnapshot;
            IReadOnlyList<HardwareSensorSnapshot> sensors=hardwareSnapshot?.Sensors??Array.Empty<HardwareSensorSnapshot>();
            bool isNewHardwareSnapshot=hardwareSnapshot is not null
                &&hardwareSnapshot.ObservedAt!=_lastUiHardwareSnapshotObservedAt;
            if(isNewHardwareSnapshot)
                _lastUiHardwareSnapshotObservedAt=hardwareSnapshot!.ObservedAt;
            if(isNewHardwareSnapshot||hardwareSnapshot is null)
            {
                // Resolve all dashboard sensors once per immutable hardware snapshot.
                // The worker publishes a new snapshot every poll; repeated UI ticks can
                // reuse these references without rescanning the full sensor collection.
                _cachedCpuTemperatureSource=HardwareSensorSelector.FindCpuSensor(sensors,SensorType.Temperature,"CPU Package");
                _cachedCpuLoadSource=FindSensor(sensors,HardwareType.Cpu,SensorType.Load,"CPU Total")
                    ??FindSensor(sensors,HardwareType.Cpu,SensorType.Load);
                _cachedCpuClockSource=HardwareSensorSelector.FindCpuSensor(sensors,SensorType.Clock,"CPU Core #1");
                _cachedCpuPowerSource=FindSensor(sensors,HardwareType.Cpu,SensorType.Power,"CPU Package")
                    ??FindSensor(sensors,HardwareType.Cpu,SensorType.Power);
                _cachedGpuTemperatureSource=FindSensor(sensors,HardwareType.GpuNvidia,SensorType.Temperature)
                    ??FindSensor(sensors,HardwareType.GpuAmd,SensorType.Temperature)
                    ??FindSensor(sensors,HardwareType.GpuIntel,SensorType.Temperature);
                _cachedGpuLoadSource=FindSensor(sensors,HardwareType.GpuNvidia,SensorType.Load,"GPU Core")
                    ??FindSensor(sensors,HardwareType.GpuAmd,SensorType.Load)
                    ??FindSensor(sensors,HardwareType.GpuIntel,SensorType.Load);
                _cachedGpuClockSource=FindSensor(sensors,HardwareType.GpuNvidia,SensorType.Clock)
                    ??FindSensor(sensors,HardwareType.GpuAmd,SensorType.Clock)
                    ??FindSensor(sensors,HardwareType.GpuIntel,SensorType.Clock);
                HardwareSensorSnapshot? gpuMemoryAnchor=_cachedGpuTemperatureSource
                    ??_cachedGpuLoadSource
                    ??_cachedGpuClockSource;
                if(gpuMemoryAnchor is null)
                {
                    foreach(var sensor in sensors)
                    {
                        if(sensor.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel
                            &&sensor.SensorType is SensorType.SmallData or SensorType.Data
                            &&sensor.Name.Contains("Memory",StringComparison.OrdinalIgnoreCase))
                        {
                            gpuMemoryAnchor=sensor;
                            break;
                        }
                    }
                }

                if(gpuMemoryAnchor is not null)
                {
                    var gpuMemory=GpuMemorySensorSelector.Select(
                        sensors,gpuMemoryAnchor.HardwareType,gpuMemoryAnchor.HardwareName);
                    _cachedVramUsedSource=gpuMemory.DedicatedUsed;
                    _cachedVramTotalSource=gpuMemory.DedicatedTotal;
                    _cachedVramSharedUsedSource=gpuMemory.SharedUsed;
                    _cachedVramSharedTotalSource=gpuMemory.SharedTotal;
                }
                else
                {
                    _cachedVramUsedSource=null;
                    _cachedVramTotalSource=null;
                    _cachedVramSharedUsedSource=null;
                    _cachedVramSharedTotalSource=null;
                }
                _cachedGpuPowerSource=FindSensor(sensors,HardwareType.GpuNvidia,SensorType.Power)
                    ??FindSensor(sensors,HardwareType.GpuAmd,SensorType.Power)
                    ??FindSensor(sensors,HardwareType.GpuIntel,SensorType.Power);
                var cpuLoadSensor=FindSensorForMetricId(sensors,HardwareType.Cpu,SensorType.Load,"CPU Total");
                if(cpuLoadSensor is not null)_cpuLoadMetricId=cpuLoadSensor.MetricId;
                var gpuLoadSensor=FindSensorForMetricId(sensors,HardwareType.GpuNvidia,SensorType.Load,"GPU Core")
                    ??FindSensorForMetricId(sensors,HardwareType.GpuAmd,SensorType.Load,"GPU Core")
                    ??FindSensorForMetricId(sensors,HardwareType.GpuIntel,SensorType.Load,"GPU Core");
                if(gpuLoadSensor is not null)_gpuLoadMetricId=gpuLoadSensor.MetricId;
            }

            float? cpuT=_cachedCpuTemperatureSource?.Value;
            float? cpuL=_cachedCpuLoadSource?.Value;
            float? cpuF=_cachedCpuClockSource?.Value;
            float? cpuP=_cachedCpuPowerSource?.Value;
            float? gpuT=_cachedGpuTemperatureSource?.Value;
            float? gpuL=_cachedGpuLoadSource?.Value;
            float? gpuF=_cachedGpuClockSource?.Value;
            float? vram=GetDataInGb(_cachedVramUsedSource);
            float? vramTotal=GetDataInGb(_cachedVramTotalSource);
            float? sharedVram=GetDataInGb(_cachedVramSharedUsedSource);
            float? sharedVramTotal=GetDataInGb(_cachedVramSharedTotalSource);
            float? gpuP=_cachedGpuPowerSource?.Value;
            // Storage sensor discovery only changes with a new hardware snapshot.
            // Reuse the selected sensor references on the intervening UI ticks.
            if(isNewHardwareSnapshot||hardwareSnapshot is null)
            {
                _cachedDiskTemperatureSource=null;
                _cachedWearSensorSource=null;
                foreach(var sensor in sensors)
                {
                    if(sensor.HardwareType!=HardwareType.Storage
                        ||!sensor.Value.HasValue
                        ||!float.IsFinite(sensor.Value.Value))
                        continue;
                    if(_cachedDiskTemperatureSource is null&&sensor.SensorType==SensorType.Temperature)
                        _cachedDiskTemperatureSource=sensor;
                    if(_cachedWearSensorSource is null
                        &&sensor.Name.Contains("Percentage Used",StringComparison.OrdinalIgnoreCase)
                        &&sensor.Value.Value>=0
                        &&sensor.Value.Value<=100)
                        _cachedWearSensorSource=sensor;
                    if(_cachedDiskTemperatureSource is not null&&_cachedWearSensorSource is not null)
                        break;
                }
            }
            HardwareSensorSnapshot? diskTemperatureSource=_cachedDiskTemperatureSource;
            HardwareSensorSnapshot? wearSensorSource=_cachedWearSensorSource;
            float? diskT=diskTemperatureSource?.Value;
            var mem=new MEMORYSTATUSEX(); bool memoryAvailable=GlobalMemoryStatusEx(mem)&&mem.ullTotalPhys>0; double total=memoryAvailable?mem.ullTotalPhys/1073741824d:0, free=memoryAvailable?mem.ullAvailPhys/1073741824d:0, used=memoryAvailable?Math.Max(0,total-free):0;
            CpuTemp.Text=FmtTemp(cpuT); CpuDetails.Text=$"Загрузка {Fmt(cpuL)} · Частота {FmtClock(cpuF)}";
            GpuTemp.Text=FmtTemp(gpuT); GpuDetails.Text=$"Загрузка {Fmt(gpuL)} · Частота {FmtClock(gpuF)}";
            UpdateTemperatureRing(CpuTempRing,cpuT,ref _lastCpuRingTemperature); UpdateTemperatureRing(GpuTempRing,gpuT,ref _lastGpuRingTemperature);
            if(isNewHardwareSnapshot)
            {
                _cachedCpuExtraSensors=FormatExtraSensors(sensors,HardwareType.Cpu,HardwareType.Motherboard,HardwareType.SuperIO,HardwareType.EmbeddedController);
                _cachedGpuExtraSensors=FormatExtraSensors(sensors,HardwareType.GpuNvidia,HardwareType.GpuAmd,HardwareType.GpuIntel);
            }
            else if(hardwareSnapshot is null)
            {
                // Do not keep presenting optional sensor details from a previous healthy
                // snapshot while the hardware monitor has no current snapshot.
                _cachedCpuExtraSensors="Дополнительные датчики не предоставлены оборудованием.";
                _cachedGpuExtraSensors="Дополнительные датчики не предоставлены оборудованием.";
            }
            CpuExtraSensors.Text=_cachedCpuExtraSensors;
            GpuExtraSensors.Text=_cachedGpuExtraSensors;
            CpuLoadBar.Visibility=cpuL.HasValue?Visibility.Visible:Visibility.Collapsed;
            GpuLoadBar.Visibility=gpuL.HasValue?Visibility.Visible:Visibility.Collapsed;
            if(cpuL.HasValue) CpuLoadBar.Value=Math.Clamp(cpuL.Value,0,100);
            if(gpuL.HasValue) GpuLoadBar.Value=Math.Clamp(gpuL.Value,0,100);
            VramUsed.Text=vram.HasValue
                ?$"Dedicated: {FmtData(vram)}"+(vramTotal.HasValue?$" / {FmtData(vramTotal)}":"")
                :"Dedicated: Н/Д";
            VramDetails.Text=sharedVram.HasValue
                ?$"Shared: {FmtData(sharedVram)}"+(sharedVramTotal.HasValue?$" / {FmtData(sharedVramTotal)}":"")
                :"Shared: Н/Д";
            double ramPercent=memoryAvailable?Math.Clamp(used/total*100,0,100):0;
            RamUsed.Text=memoryAvailable?$"{used:0.0} / {total:0.0} ГБ":"Н/Д";
            RamPercent.Text=memoryAvailable?$"Использование {ramPercent:0}% · доступно {free:0.0} ГБ":"Сведения об оперативной памяти недоступны";
            RamUsageBar.Visibility=memoryAvailable?Visibility.Visible:Visibility.Collapsed;
            if(memoryAvailable)RamUsageBar.Value=ramPercent;
            RamExtra.Text=memoryAvailable?$"Физическая память: {total:0.0} ГБ{Environment.NewLine}Занято: {used:0.0} ГБ{Environment.NewLine}Доступно: {free:0.0} ГБ{Environment.NewLine}Загрузка: {ramPercent:0}%":"Windows не предоставила сведения об оперативной памяти. Значения не подменяются нулями.";
            double commitTotal=memoryAvailable?mem.ullTotalPageFile/1073741824d:0, commitFree=memoryAvailable?mem.ullAvailPageFile/1073741824d:0, commitUsed=memoryAvailable?Math.Max(0,commitTotal-commitFree):0;
            double commitPercent=commitTotal>0?Math.Clamp(commitUsed/commitTotal*100,0,100):0;
            VirtualMemoryUsed.Text=commitTotal>0?$"{commitUsed:0.0} / {commitTotal:0.0} ГБ":"Н/Д";
            VirtualMemoryPercent.Text=commitTotal>0?$"Выделено {commitPercent:0}% · лимит доступен {commitFree:0.0} ГБ":"Сведения о виртуальной памяти недоступны";
            VirtualMemoryBar.Visibility=commitTotal>0?Visibility.Visible:Visibility.Collapsed;
            if(commitTotal>0)VirtualMemoryBar.Value=commitPercent;
            DiskTemp.Text=FmtTemp(diskT);
            var driveSnapshot=_systemDriveSnapshot;
            if(driveSnapshot is null)
            {
                DiskInfo.Text="Получение сведений о системном томе…";
                DiskUsageBar.Visibility=Visibility.Collapsed;
                DiskWear.Text="Износ ресурса: ожидание данных";
                DiskExtra.Text="Сведения о диске собираются в фоновой задаче.";
            }
            else if(!driveSnapshot.Available)
            {
                DiskInfo.Text="Сведения о системном томе временно недоступны";
                DiskUsageBar.Visibility=Visibility.Collapsed;
                DiskWear.Text="Износ ресурса: датчик недоступен";
                DiskExtra.Text=driveSnapshot.Error??"Windows не предоставила сведения о системном томе.";
            }
            else
            {
                double driveTotal=driveSnapshot.TotalBytes/1073741824d;
                double driveFree=driveSnapshot.FreeBytes/1073741824d;
                double driveUsed=Math.Max(0,driveTotal-driveFree);
                double drivePercent=driveTotal>0?Math.Clamp(driveUsed/driveTotal*100,0,100):0;
                bool driveStale=DateTime.UtcNow-driveSnapshot.ObservedAt>TimeSpan.FromSeconds(90);
                DiskInfo.Text=$"{driveSnapshot.Name} · занято {FmtCapacity(driveUsed)} / {FmtCapacity(driveTotal)} · свободно {FmtCapacity(driveFree)}";
                DiskUsageBar.Visibility=Visibility.Visible;
                DiskUsageBar.Value=drivePercent;
                string temperatureDevice=diskTemperatureSource?.HardwareName??"устройство не определено";
                string wearDevice=wearSensorSource?.HardwareName??"устройство не определено";
                DiskWear.Text=wearSensorSource?.Value is float wear
                    ?$"Износ датчика {wearDevice}: {wear:0}%"
                    :"Износ ресурса: датчик недоступен";
                DiskExtra.Text=$"Логический том: {driveSnapshot.Name}{Environment.NewLine}Занято: {FmtCapacity(driveUsed)} ({drivePercent:0}%){Environment.NewLine}Свободно: {FmtCapacity(driveFree)}{Environment.NewLine}Общий объём: {FmtCapacity(driveTotal)}{Environment.NewLine}Температура: {FmtTemp(diskT)} · {temperatureDevice}{Environment.NewLine}Износ ресурса: {(wearSensorSource?.Value is float w?$"{w:0}% · {wearDevice}":"нет достоверного датчика")}{Environment.NewLine}Данные диска обновлены: {driveSnapshot.ObservedAt.ToLocalTime():HH:mm:ss}{(driveStale? " · данные устарели":string.Empty)}{Environment.NewLine}Аппаратные датчики Storage не сопоставлены с логическим томом {driveSnapshot.Name} и могут относиться к другому накопителю.";
            }
            UpdateNetwork();
            EnqueueTelemetrySnapshot(sensors,hardwareSnapshot,memoryAvailable,used,free,total,commitUsed,commitFree,commitTotal,driveSnapshot);
            var currentFans=_currentFanReadings;
            currentFans.Clear();
            DateTime fanNowUtc=DateTime.UtcNow;
            foreach(var item in sensors)
            {
                if(item.SensorType!=SensorType.Fan)
                    continue;
                string key=item.MetricId;
                double? rpm=!item.UpdateFailed&&item.Value is float value&&float.IsFinite(value)&&value>=0?value:null;
                currentFans[key]=($"{item.HardwareType} · {item.HardwareName} · {item.Name}",rpm);
                if(!_fanChannels.TryGetValue(key,out var view))
                {
                    // Hardware identifiers can change after driver or device replacement.
                    // Bound retained WPF elements so repeated hardware churn cannot grow the UI indefinitely.
                    if(_fanChannels.Count>=MaxFanChannels)
                        continue;

                    view=new FanChannelView();
                    if(FanChannelsPanel.Children.Contains(FanEmptyState))
                        FanChannelsPanel.Children.Remove(FanEmptyState);
                    FanChannelsPanel.Children.Add(view.Container);
                    _fanChannels[key]=view;
                }
                view.Name=currentFans[key].Name;
                if(isNewHardwareSnapshot)
                    view.LastSeenUtc=hardwareSnapshot!.ObservedAt.UtcDateTime;
            }
            int activeFanChannels=0,unavailableFanChannels=0;
            foreach(var entry in _fanChannels)
            {
                bool present=currentFans.TryGetValue(entry.Key,out var current);
                bool unavailable=entry.Value.LastSeenUtc.HasValue
                    &&(fanNowUtc-entry.Value.LastSeenUtc.Value).TotalSeconds>30;
                bool available=present&&current.Rpm.HasValue&&!unavailable;
                entry.Value.Label.Text=available?$"{current.Name}: {current.Rpm:0} об/мин":present?$"{current.Name}: Н/Д":$"{entry.Value.Name} · Н/Д";
                if(isNewHardwareSnapshot)
                {
                    entry.Value.History.Enqueue(available?current.Rpm:null);
                    while(entry.Value.History.Count>90)entry.Value.History.Dequeue();
                    DrawMiniMetric(entry.Value.Graph,entry.Value.History,Brushes.MediumPurple);
                }
                if(unavailable) unavailableFanChannels++;
                else activeFanChannels++;
                if(unavailable!=entry.Value.IsUnavailable)
                {
                    if(unavailable)
                    {
                        FanChannelsPanel.Children.Remove(entry.Value.Container);
                        UnavailableFanChannelsPanel.Children.Add(entry.Value.Container);
                    }
                    else
                    {
                        UnavailableFanChannelsPanel.Children.Remove(entry.Value.Container);
                        if(FanChannelsPanel.Children.Contains(FanEmptyState))
                            FanChannelsPanel.Children.Remove(FanEmptyState);
                        FanChannelsPanel.Children.Add(entry.Value.Container);
                    }
                    entry.Value.IsUnavailable=unavailable;
                }
            }
            if(activeFanChannels==0)
            {
                if(!FanChannelsPanel.Children.Contains(FanEmptyState))
                    FanChannelsPanel.Children.Add(FanEmptyState);
            }
            else if(FanChannelsPanel.Children.Contains(FanEmptyState))
                FanChannelsPanel.Children.Remove(FanEmptyState);
            // Retain unavailable channels briefly for diagnostics, then release their WPF controls
            // and bounded history. A returning sensor is recreated on the next snapshot.
            if(isNewHardwareSnapshot)
            {
                List<string>? expiredFanKeys=null;
                foreach(var entry in _fanChannels)
                {
                    if(entry.Value.LastSeenUtc.HasValue
                        &&fanNowUtc-entry.Value.LastSeenUtc.Value>FanChannelRetention)
                    {
                        expiredFanKeys??=new List<string>();
                        expiredFanKeys.Add(entry.Key);
                    }
                }

                if(expiredFanKeys is not null)
                {
                    foreach(string key in expiredFanKeys)
                    {
                        FanChannelView expired=_fanChannels[key];
                        if(expired.IsUnavailable)
                            UnavailableFanChannelsPanel.Children.Remove(expired.Container);
                        else
                            FanChannelsPanel.Children.Remove(expired.Container);
                        _fanChannels.Remove(key);
                    }

                    unavailableFanChannels=Math.Max(0,unavailableFanChannels-expiredFanKeys.Count);
                }
            }

            UnavailableFansExpander.Header=$"Недоступные каналы ({unavailableFanChannels})";
            UnavailableFansExpander.Visibility=unavailableFanChannels>0?Visibility.Visible:Visibility.Collapsed;
            if(_fanChannels.Count==0)
                FanAvailability.Text="Датчики оборотов не обнаружены. Это не доказывает неисправность вентиляторов.";
            else
                FanAvailability.Text=$"Активные каналы: {activeFanChannels}. Недоступные более 30 секунд: {unavailableFanChannels}.";
            PowerInfo.Text=$"Мощность CPU {FmtPower(cpuP)} · GPU {FmtPower(gpuP)}";
            var throttle=sensors.Any(x=>x.SensorType==SensorType.Control&&x.Name.Contains("thrott",StringComparison.OrdinalIgnoreCase)&&x.Value>0); ThrottleInfo.Text=throttle?"Обнаружен активный индикатор ограничения": "Троттлинг: отдельный датчик не предоставлен";
            if(isNewHardwareSnapshot)
            {
                _history.Enqueue((hardwareSnapshot!.ObservedAt.LocalDateTime,cpuL,gpuL,cpuT,gpuT));
                while(_history.Count>900)_history.Dequeue();
                DrawMiniHistories();
            }
            if(GameOnlyCheck.IsChecked==true)
            {
                bool gameRunning=_gameRunning;
                if(!gameRunning)
                {
                    // A manual hide applies only to the current foreground-game session.
                    _overlayManuallyHidden=false;
                    if(_overlay?.IsVisible==true)
                    {
                        _overlay.Hide();
                        OverlayButton.Content="Оверлей · F10";
                    }
                }
                else if(!_overlayManuallyHidden && _overlay?.IsVisible!=true)
                {
                    var overlay=EnsureOverlay();
                    overlay.SetOpacity(OpacitySlider.Value/100d);
                    overlay.SetCaptureExclusion(HideCaptureCheck.IsChecked==true);
                    overlay.Show();
                    OverlayButton.Content="Скрыть · F10";
                }
            }
            else
            {
                // A manual hide only suppresses automatic display while Game Only is enabled.
                _overlayManuallyHidden=false;
            }
            // A hidden overlay does not need UI updates. Automatic display above is resolved
            // first, so a newly shown overlay receives current values in this same UI cycle.
            if(_overlay?.IsVisible==true)
                _overlay.SetValues(FmtTemp(cpuT),Fmt(cpuL),FmtTemp(gpuT),Fmt(gpuL),memoryAvailable?$"{used:0.0} ГБ":"Н/Д",vram.HasValue?FmtData(vram):"Н/Д");
            int failedHardwareCount=hardwareSnapshot?.FailedHardwareCount??0;
            string hardwareStatus=failedHardwareCount>0
                ?$" · ошибки опроса датчиков: {failedHardwareCount}"
                :string.Empty;
            if(hardwareSnapshot?.EnumerationIncomplete==true)
                hardwareStatus+=" · часть метаданных датчиков временно недоступна";
            if(hardwareStatus.Length==0)
            {
                hardwareStatus=hardwareSnapshot?.Error is { Length: > 0 } hardwareError
                    ? " · "+hardwareError
                    :hardwareSnapshot is null
                        ? " · датчики инициализируются"
                        :DateTimeOffset.UtcNow-hardwareSnapshot.ObservedAt>TimeSpan.FromSeconds(3)
                            ? " · последнее измерение датчиков устарело"
                            :string.Empty;
            }

            if(_telemetryWriter is { } telemetryWriter)
            {
                long dropped=telemetryWriter.DroppedSampleCount;
                long failed=telemetryWriter.FailedSampleCount;
                int bufferedBatches=telemetryWriter.SpoolPendingBatchCount;
                long bufferedKilobytes=telemetryWriter.SpoolPendingBytes/1024;
                long spoolFailures=telemetryWriter.SpoolFailureCount;
                long transientSqliteFailures=telemetryWriter.TransientSqliteFailureCount;
                long permanentSqliteFailures=telemetryWriter.PermanentSqliteFailureCount;
                long unknownSqliteFailures=telemetryWriter.UnknownSqliteFailureCount;
                int quarantinedBatches=telemetryWriter.SpoolQuarantinedBatchCount;
                int startupRecoveryFailures=telemetryWriter.SpoolStartupRecoveryFailureCount;
                string storageState=_telemetryStoreReady?"SQLite":"SQLite недоступна";
                string bufferStatus=bufferedBatches>0
                    ?$" · резерв {bufferedBatches} пак. / {bufferedKilobytes} КБ"
                    :_telemetrySpool is null?" · резервный буфер недоступен":string.Empty;
                string spoolError=spoolFailures>0?$" · ошибок буфера {spoolFailures}":string.Empty;
                string spoolRecoveryError=startupRecoveryFailures>0
                    ?$" · ошибок восстановления буфера {startupRecoveryFailures}"
                    :string.Empty;
                string sqliteFailures=transientSqliteFailures+permanentSqliteFailures+unknownSqliteFailures>0
                    ?$" · SQLite сбои: врем. {transientSqliteFailures}, пост. {permanentSqliteFailures}, проч. {unknownSqliteFailures}"
                    :string.Empty;
                string quarantineStatus=quarantinedBatches>0?$" · карантин {quarantinedBatches}":string.Empty;
                string error=telemetryWriter.LastError is { Length: > 0 } lastError
                    ? " · последняя ошибка: "+lastError
                    : string.Empty;
                StatusText.Text=$"{DateTime.Now:HH:mm:ss} · {storageState}{bufferStatus} · потери {dropped} · ошибки записи {failed}{spoolError}{spoolRecoveryError}{sqliteFailures}{quarantineStatus}{error}{hardwareStatus}";
            }
            else if(_telemetryInitializationError is { } storageError)
            {
                StatusText.Text=$"{DateTime.Now:HH:mm:ss} · сохранение истории недоступно: {storageError}{hardwareStatus}";
            }
            else
            {
                StatusText.Text=$"{DateTime.Now:HH:mm:ss} · аппаратный опрос в фоне · F10 оверлей · значения Н/Д означают отсутствие доступного датчика{hardwareStatus}";
            }
        } catch(Exception ex) { StatusText.Text="Ошибка телеметрии: "+ex.Message; }
    }
    private void EnqueueTelemetrySnapshot(
        IReadOnlyCollection<HardwareSensorSnapshot> sensors,
        HardwareMonitorSnapshot? hardwareSnapshot,
        bool memoryAvailable,double memoryUsedGb,double memoryFreeGb,double memoryTotalGb,
        double commitUsedGb,double commitFreeGb,double commitTotalGb,
        SystemDriveSnapshot? driveSnapshot)
    {
        var writer=_telemetryWriter;
        if(writer is null)return;

        var timestamp=DateTimeOffset.UtcNow;
        var batch=_telemetryBatchBuffer;
        batch.Clear();
        DateTimeOffset? hardwareTelemetryTimestamp=null;

        // Hardware samples are persisted once per completed background poll and use the
        // poll's actual observation time, not the UI timer's potentially repeated timestamp.
        if(hardwareSnapshot is { Error:null }
            &&hardwareSnapshot.ObservedAt!=_lastHardwareTelemetryObservedAt)
        {
            hardwareTelemetryTimestamp=hardwareSnapshot.ObservedAt;
            var seenSensorIds=_seenSensorIds;
            seenSensorIds.Clear();
            foreach(var item in sensors)
            {
                string metricId=item.MetricId;
                bool available=!item.UpdateFailed
                    &&item.Value.HasValue
                    &&float.IsFinite(item.Value.Value);
                double? value=available?item.Value!.Value:null;
                var status=item.UpdateFailed
                    ?TelemetryValueStatus.UpdateFailed
                    :available?TelemetryValueStatus.Available:TelemetryValueStatus.TemporarilyUnavailable;
                var definition=new TelemetryMetricDefinition(
                    metricId,metricId,item.HardwareType.ToString(),item.Name,item.Unit);
                _knownSensorMetrics[metricId]=definition;
                seenSensorIds.Add(metricId);
                batch.Add(new TelemetryWrite(definition,
                    new TelemetrySample(hardwareTelemetryTimestamp.Value,value,status)));
            }

            // Only a complete metadata enumeration can prove that a previously known sensor
            // is absent. If any sensor metadata getter failed, preserve missing metrics as
            // UpdateFailed rather than recording a false physical-detachment event.
            TelemetryValueStatus missingSensorStatus=hardwareSnapshot.EnumerationIncomplete
                ?TelemetryValueStatus.UpdateFailed
                :TelemetryValueStatus.NotDetected;
            foreach(var entry in _knownSensorMetrics)
            {
                if(seenSensorIds.Contains(entry.Key))continue;
                batch.Add(new TelemetryWrite(entry.Value,
                    new TelemetrySample(hardwareTelemetryTimestamp.Value,null,missingSensorStatus)));
            }
        }

        AddSystemMetric(batch,timestamp,"system/memory/used_gb","memory","Оперативная память · занято","GB",memoryAvailable?memoryUsedGb:null);
        AddSystemMetric(batch,timestamp,"system/memory/available_gb","memory","Оперативная память · доступно","GB",memoryAvailable?memoryFreeGb:null);
        AddSystemMetric(batch,timestamp,"system/memory/total_gb","memory","Оперативная память · всего","GB",memoryAvailable?memoryTotalGb:null);
        AddSystemMetric(batch,timestamp,"system/memory/usage_percent","memory","Оперативная память · загрузка","%",memoryAvailable&&memoryTotalGb>0?memoryUsedGb/memoryTotalGb*100:null);
        AddSystemMetric(batch,timestamp,"system/virtual_memory/used_gb","virtual_memory","Виртуальная память · занято","GB",commitTotalGb>0?commitUsedGb:null);
        AddSystemMetric(batch,timestamp,"system/virtual_memory/available_gb","virtual_memory","Виртуальная память · доступно","GB",commitTotalGb>0?commitFreeGb:null);
        AddSystemMetric(batch,timestamp,"system/virtual_memory/total_gb","virtual_memory","Виртуальная память · всего","GB",commitTotalGb>0?commitTotalGb:null);

        string adapterSuffix=string.IsNullOrWhiteSpace(_activeAdapterId)?"unselected":_activeAdapterId;
        DateTimeOffset? networkTelemetryTimestamp=null;
        if(_currentNetworkObservedAt.HasValue
            &&_currentNetworkObservedAt!=_lastNetworkTelemetryObservedAt)
        {
            networkTelemetryTimestamp=new DateTimeOffset(
                DateTime.SpecifyKind(_currentNetworkObservedAt.Value,DateTimeKind.Utc));
            AddSystemMetric(batch,networkTelemetryTimestamp.Value,$"network/{adapterSuffix}/download_bytes_per_sec","network","Сеть · входящая скорость","B/s",_currentNetworkDownBytesPerSec);
            AddSystemMetric(batch,networkTelemetryTimestamp.Value,$"network/{adapterSuffix}/upload_bytes_per_sec","network","Сеть · исходящая скорость","B/s",_currentNetworkUpBytesPerSec);
        }

        DateTimeOffset? driveTelemetryTimestamp=null;
        if(driveSnapshot is not null
            &&driveSnapshot.ObservedAt!=_lastSystemDriveTelemetryObservedAt)
        {
            TimeSpan driveSnapshotAge=DateTime.UtcNow-driveSnapshot.ObservedAt;
            if(driveSnapshotAge>=TimeSpan.Zero&&driveSnapshotAge<=TimeSpan.FromSeconds(90))
            {
                driveTelemetryTimestamp=new DateTimeOffset(
                    DateTime.SpecifyKind(driveSnapshot.ObservedAt,DateTimeKind.Utc));
                bool driveAvailable=driveSnapshot.Available;
                double? driveTotalGb=driveAvailable?driveSnapshot.TotalBytes/1073741824d:null;
                double? driveFreeGb=driveAvailable?driveSnapshot.FreeBytes/1073741824d:null;
                double? driveUsedGb=driveAvailable?Math.Max(0,driveTotalGb!.Value-driveFreeGb!.Value):null;
                AddSystemMetric(batch,driveTelemetryTimestamp.Value,"system/disk/used_gb","disk","Системный том · занято","GB",driveUsedGb);
                AddSystemMetric(batch,driveTelemetryTimestamp.Value,"system/disk/free_gb","disk","Системный том · свободно","GB",driveFreeGb);
                AddSystemMetric(batch,driveTelemetryTimestamp.Value,"system/disk/total_gb","disk","Системный том · всего","GB",driveTotalGb);
                AddSystemMetric(batch,driveTelemetryTimestamp.Value,"system/disk/usage_percent","disk","Системный том · загрузка","%",driveTotalGb is > 0&&driveUsedGb.HasValue?driveUsedGb.Value/driveTotalGb.Value*100:null);
            }
        }

        bool batchAccepted=writer.TryEnqueueBatch(batch);
        if(batchAccepted)
        {
            if(hardwareTelemetryTimestamp.HasValue)
                _lastHardwareTelemetryObservedAt=hardwareTelemetryTimestamp.Value;
            if(driveTelemetryTimestamp.HasValue&&driveSnapshot is not null)
                _lastSystemDriveTelemetryObservedAt=driveSnapshot.ObservedAt;
            if(networkTelemetryTimestamp.HasValue&&_currentNetworkObservedAt.HasValue)
                _lastNetworkTelemetryObservedAt=_currentNetworkObservedAt.Value;
        }
    }

    private void AddSystemMetric(
        ICollection<TelemetryWrite> batch,DateTimeOffset timestamp,string metricId,string component,string displayName,string unit,double? value)
    {
        if(!_systemMetricDefinitions.TryGetValue(metricId,out var definition)
            ||!string.Equals(definition.Component,component,StringComparison.Ordinal)
            ||!string.Equals(definition.DisplayName,displayName,StringComparison.Ordinal)
            ||!string.Equals(definition.Unit,unit,StringComparison.Ordinal))
        {
            definition=new TelemetryMetricDefinition(metricId,metricId,component,displayName,unit);
            _systemMetricDefinitions[metricId]=definition;
        }

        bool available=value.HasValue&&double.IsFinite(value.Value);
        var status=available
            ?TelemetryValueStatus.Available
            :TelemetryValueStatus.TemporarilyUnavailable;
        batch.Add(new TelemetryWrite(
            definition,
            new TelemetrySample(timestamp,available?value:null,status)));
    }

    private void RefreshSystemDriveSnapshotIfDue()
    {
        DateTime now=DateTime.UtcNow;
        if(_shutdownStarted||_systemDriveRefreshPending
            ||now-_lastSystemDriveRefresh<TimeSpan.FromSeconds(30))return;
        _systemDriveRefreshPending=true;
        _lastSystemDriveRefresh=now;
        _systemDriveRefreshTask=RefreshSystemDriveSnapshotAsync();
    }

    private async Task RefreshSystemDriveSnapshotAsync()
    {
        try
        {
            SystemDriveSnapshot snapshot=await Task.Run(CollectSystemDriveSnapshot);
            if(!_shutdownStarted)_systemDriveSnapshot=snapshot;
        }
        catch(Exception ex)
        {
            Debug.WriteLine("System drive background refresh failed: "+ex);
            if(!_shutdownStarted)
                _systemDriveSnapshot=new SystemDriveSnapshot(false,string.Empty,0,0,DateTime.UtcNow,ex.Message);
        }
        finally
        {
            _systemDriveRefreshPending=false;
        }
    }

    private static SystemDriveSnapshot CollectSystemDriveSnapshot()
    {
        DateTime observedAt=DateTime.UtcNow;
        try
        {
            string systemRoot=System.IO.Path.GetPathRoot(Environment.SystemDirectory)??string.Empty;
            if(string.IsNullOrWhiteSpace(systemRoot))
                return new SystemDriveSnapshot(false,string.Empty,0,0,observedAt,"Не удалось определить системный том.");

            var drive=DriveInfo.GetDrives().FirstOrDefault(d=>
                d.DriveType==DriveType.Fixed
                &&string.Equals(d.Name,systemRoot,StringComparison.OrdinalIgnoreCase));
            if(drive is null||!drive.IsReady)
                return new SystemDriveSnapshot(false,systemRoot,0,0,observedAt,"Системный том недоступен.");

            long total=drive.TotalSize;
            long free=drive.AvailableFreeSpace;
            if(total<=0||free<0||free>total)
                return new SystemDriveSnapshot(false,drive.Name,0,0,observedAt,"Windows вернула некорректные сведения о диске.");

            return new SystemDriveSnapshot(true,drive.Name,total,free,observedAt,null);
        }
        catch(Exception ex)
        {
            return new SystemDriveSnapshot(false,string.Empty,0,0,observedAt,ex.Message);
        }
    }

    private void LoadNetworkAdapterPreference()
    {
        try
        {
            // Startup only reads the saved preference; do not request registry write access.
            using var key=Registry.CurrentUser.OpenSubKey(@"Software\flekks",false);
            _selectedAdapterId=key?.GetValue("NetworkAdapterId") as string;
        }
        catch(Exception ex)
        {
            _selectedAdapterId=null;
            Debug.WriteLine("Network adapter preference could not be read: "+ex);
        }
        _networkSelectionVersion++;
    }

    private void ApplyNetworkAdapterList(IReadOnlyList<NetworkAdapterOption> options)
    {
        _networkAdapterInitialized=false;
        NetworkAdapterCombo.ItemsSource=options;
        NetworkAdapterCombo.DisplayMemberPath=nameof(NetworkAdapterOption.Name);
        var selected=options.FirstOrDefault(o=>o.Id==(_selectedAdapterId??"AUTO"))??options[0];
        NetworkAdapterCombo.SelectedItem=selected;
        _networkAdapterInitialized=true;
        _lastAdapterRefresh=DateTime.UtcNow;
    }

    private void NetworkAdapter_Changed(object sender,System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if(!_networkAdapterInitialized||NetworkAdapterCombo.SelectedItem is not NetworkAdapterOption option)return;
        _selectedAdapterId=option.Id=="AUTO"?null:option.Id;
        _networkSelectionVersion++;
        try
        {
            using var key=Registry.CurrentUser.CreateSubKey(@"Software\flekks");
            if(_selectedAdapterId is null)key?.DeleteValue("NetworkAdapterId",false);
            else key?.SetValue("NetworkAdapterId",_selectedAdapterId);
        }
        catch(Exception ex)
        {
            Debug.WriteLine("Network adapter preference could not be saved: "+ex);
        }
        _netPrimed=false;
    }

    private static uint? GetBestIpv4InterfaceIndex()
    {
        try
        {
            uint destination=BitConverter.ToUInt32(IPAddress.Parse("1.1.1.1").GetAddressBytes(),0);
            return GetBestInterface(destination,out uint index)==0?index:null;
        }
        catch { return null; }
    }

    private static uint? GetIpv4InterfaceIndex(NetworkInterface adapter)
    {
        try { return (uint?)adapter.GetIPProperties().GetIPv4Properties()?.Index; }
        catch { return null; }
    }

    private static bool HasIpv4Gateway(NetworkInterface adapter)
    {
        try { return adapter.GetIPProperties().GatewayAddresses.Any(g=>g.Address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork&&!IPAddress.IsLoopback(g.Address)); }
        catch { return false; }
    }

    private static IPAddress? GetIpv4Gateway(NetworkInterface adapter)
    {
        try { return adapter.GetIPProperties().GatewayAddresses.Select(g=>g.Address).FirstOrDefault(a=>a.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork&&!IPAddress.IsLoopback(a)); }
        catch { return null; }
    }

    private void UpdateNetwork()
    {
        if(_shutdownStarted||_networkUpdatePending)return;
        _networkUpdatePending=true;
        _networkUpdateTask=UpdateNetworkAsync();
    }

    private async Task UpdateNetworkAsync()
    {
        try
        {
            DateTime now=DateTime.UtcNow;
            bool refreshAdapters=(now-_lastAdapterRefresh).TotalSeconds>30;
            int selectionVersion=_networkSelectionVersion;
            string? selectedAdapterId=_selectedAdapterId;
            NetworkSnapshot snapshot=await Task.Run(()=>CollectNetworkSnapshot(selectedAdapterId,refreshAdapters));
            if(_shutdownStarted||selectionVersion!=_networkSelectionVersion)return;

            _currentNetworkObservedAt=snapshot.ObservedAt;
            if(snapshot.AdapterOptions is not null)
                ApplyNetworkAdapterList(snapshot.AdapterOptions);

            if(snapshot.AdapterId is null)
            {
                _currentNetworkDownBytesPerSec=null; _currentNetworkUpBytesPerSec=null;
                _netPrimed=false; _activeAdapterId=null;
                NetDown.Text="↓ Н/Д"; NetUp.Text="↑ Н/Д";
                _networkHistory.Enqueue((null,null));
            }
            else
            {
                if(!string.Equals(_activeAdapterId,snapshot.AdapterId,StringComparison.Ordinal))
                {
                    _netPrimed=false;
                    _activeAdapterId=snapshot.AdapterId;
                }
                double sec=Math.Max((snapshot.ObservedAt-_lastNet).TotalSeconds,.1);
                double? down=_netPrimed&&snapshot.BytesReceived>=_lastRecv
                    ?(snapshot.BytesReceived-_lastRecv)/sec:null;
                double? up=_netPrimed&&snapshot.BytesSent>=_lastSent
                    ?(snapshot.BytesSent-_lastSent)/sec:null;
                _currentNetworkDownBytesPerSec=down; _currentNetworkUpBytesPerSec=up;
                NetDown.Text=down.HasValue?$"↓ {down.Value/1_000_000d:0.00} МБ/с":"↓ —";
                NetUp.Text=up.HasValue?$"↑ {up.Value/1_000_000d:0.00} МБ/с":"↑ —";
                _lastRecv=snapshot.BytesReceived; _lastSent=snapshot.BytesSent;
                _lastNet=snapshot.ObservedAt; _netPrimed=true;
                _networkHistory.Enqueue((down,up));
            }
            while(_networkHistory.Count>90)_networkHistory.Dequeue();
            DrawNetworkHistory();

            if(!_pingPending&&(now-_lastPing).TotalSeconds>=5)
            {
                _pingPending=true;
                _lastPing=now;
                _networkPingTask=UpdatePingAsync(snapshot.Gateway);
            }
        }
        catch(Exception ex)
        {
            if(!_shutdownStarted)
            {
                _currentNetworkDownBytesPerSec=null; _currentNetworkUpBytesPerSec=null;
                _currentNetworkObservedAt=DateTime.UtcNow;
                _netPrimed=false;
                NetDown.Text="↓ Н/Д";NetUp.Text="↑ Н/Д";
                PingText.Text="Проверка сети временно недоступна";
                _networkHistory.Enqueue((null,null));
                while(_networkHistory.Count>90)_networkHistory.Dequeue();
                DrawNetworkHistory();
            }
            Debug.WriteLine("Network monitoring update failed: "+ex);
        }
        finally
        {
            _networkUpdatePending=false;
        }
    }

    private static NetworkSnapshot CollectNetworkSnapshot(string? selectedAdapterId,bool includeAdapterOptions)
    {
        DateTime observedAt=DateTime.UtcNow;
        NetworkInterface[] adapters=NetworkInterface.GetAllNetworkInterfaces();
        IReadOnlyList<NetworkAdapterOption>? options=null;
        if(includeAdapterOptions)
        {
            var adapterOptions=new List<NetworkAdapterOption>
            {
                new("AUTO","Автоматически (основное подключение)")
            };
            adapterOptions.AddRange(adapters.Select(n=>new NetworkAdapterOption(
                n.Id,$"{n.Name} · {n.NetworkInterfaceType} · {(n.OperationalStatus==OperationalStatus.Up?"подключён":"не подключён")}")));
            if(!string.IsNullOrWhiteSpace(selectedAdapterId)&&!adapters.Any(n=>n.Id==selectedAdapterId))
                adapterOptions.Add(new NetworkAdapterOption(selectedAdapterId,"Сохранённый адаптер недоступен"));
            options=adapterOptions;
        }

        NetworkInterface? selected=null;
        if(!string.IsNullOrWhiteSpace(selectedAdapterId))
            selected=adapters.FirstOrDefault(n=>n.Id==selectedAdapterId&&n.OperationalStatus==OperationalStatus.Up);
        else
        {
            uint? bestIndex=GetBestIpv4InterfaceIndex();
            if(bestIndex.HasValue)
                selected=adapters.FirstOrDefault(n=>n.OperationalStatus==OperationalStatus.Up
                    &&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback
                    &&GetIpv4InterfaceIndex(n)==bestIndex.Value);
            selected??=adapters.Where(n=>n.OperationalStatus==OperationalStatus.Up
                    &&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
                .OrderByDescending(HasIpv4Gateway).FirstOrDefault();
        }

        if(selected is null)
            return new NetworkSnapshot(observedAt,null,0,0,null,options);

        var statistics=selected.GetIPv4Statistics();
        return new NetworkSnapshot(observedAt,selected.Id,statistics.BytesReceived,
            statistics.BytesSent,GetIpv4Gateway(selected),options);
    }

    private async Task UpdatePingAsync(IPAddress? gateway)
    {
        try
        {
            var gatewayTask=PingAddressAsync(gateway);
            var internetTask=PingAddressAsync(IPAddress.Parse("1.1.1.1"));
            await Task.WhenAll(gatewayTask,internetTask);
            if(_shutdownStarted)return;

            var gatewayResult=await gatewayTask;
            var internetResult=await internetTask;
            PingText.Text=$"{gatewayResult.DisplayText} · Интернет {internetResult.DisplayText}";
            EnqueuePingTelemetry(gatewayResult,internetResult);
        }
        catch(Exception ex)
        {
            if(!_shutdownStarted)
                PingText.Text="Проверка сети временно недоступна";
            Debug.WriteLine("Network ping update failed: "+ex);
        }
        finally
        {
            _pingPending=false;
        }
    }

    private void EnqueuePingTelemetry(PingResult gateway,PingResult internet)
    {
        var writer=_telemetryWriter;
        if(writer is null)return;

        // Ping uses the operating system's route selection and is not bound to the
        // adapter selected for throughput monitoring. Keep these metrics system-wide.
        DateTimeOffset timestamp=DateTimeOffset.UtcNow;
        var batch=new[]
        {
            CreatePingTelemetryWrite(
                "network/gateway_ping_ms",
                "Сеть · задержка до шлюза",
                timestamp,
                gateway),
            CreatePingTelemetryWrite(
                "network/internet_ping_ms",
                "Сеть · задержка до интернета",
                timestamp,
                internet)
        };
        writer.TryEnqueueBatch(batch);
    }

    private static TelemetryWrite CreatePingTelemetryWrite(
        string metricId,string displayName,DateTimeOffset timestamp,PingResult result)
    {
        return new TelemetryWrite(
            new TelemetryMetricDefinition(metricId,metricId,"network",displayName,"ms"),
            new TelemetrySample(timestamp,result.RoundtripTimeMs,result.Status));
    }

    private static async Task<PingResult> PingAddressAsync(IPAddress? address)
    {
        if(address is null)
            return new PingResult("Н/Д",null,TelemetryValueStatus.NotDetected);
        try
        {
            using var ping=new Ping();
            var reply=await ping.SendPingAsync(address,700);
            return reply.Status==IPStatus.Success
                ?new PingResult($"{reply.RoundtripTime} ms",reply.RoundtripTime,TelemetryValueStatus.Available)
                :new PingResult("тайм-аут",null,TelemetryValueStatus.TemporarilyUnavailable);
        }
        catch
        {
            return new PingResult("ошибка",null,TelemetryValueStatus.TemporarilyUnavailable);
        }
    }

    private void DrawNetworkHistory()
    {
        NetworkMiniHistory.Children.Clear();
        int count=_networkHistory.Count;
        if(count<2||NetworkMiniHistory.ActualWidth<2||NetworkMiniHistory.ActualHeight<2)return;

        // The history is already bounded. Enumerate the queue directly instead of
        // allocating a new 90-element array on every network refresh.
        double max=0;
        foreach(var sample in _networkHistory)
        {
            if(sample.Down.HasValue&&double.IsFinite(sample.Down.Value))
                max=Math.Max(max,sample.Down.Value);
            if(sample.Up.HasValue&&double.IsFinite(sample.Up.Value))
                max=Math.Max(max,sample.Up.Value);
        }
        if(max<=0)return;

        DrawNetworkSeries(_networkHistory,true,Brushes.MediumPurple,max,count);
        DrawNetworkSeries(_networkHistory,false,Brushes.Plum,max,count);
    }

    private void DrawNetworkSeries(
        Queue<(double? Down,double? Up)> samples,
        bool download,
        Brush brush,
        double max,
        int count)
    {
        Polyline? segment=null;
        int index=0;
        foreach(var sample in samples)
        {
            double? value=download?sample.Down:sample.Up;
            if(!value.HasValue||!double.IsFinite(value.Value))
            {
                segment=null;
                index++;
                continue;
            }

            if(segment is null)
            {
                segment=new Polyline{Stroke=brush,StrokeThickness=1.4,Opacity=.9};
                NetworkMiniHistory.Children.Add(segment);
            }

            double px=index/(double)Math.Max(1,count-1)*NetworkMiniHistory.ActualWidth;
            double py=NetworkMiniHistory.ActualHeight-Math.Clamp(value.Value/max,0,1)*NetworkMiniHistory.ActualHeight;
            segment.Points.Add(new Point(px,py));
            index++;
        }
    }

    private sealed class FanChannelView
    {
        public StackPanel Container { get; }=new();
        public TextBlock Label { get; }=new(){Foreground=(Brush)Application.Current.MainWindow.FindResource("TextBrush"),FontSize=11,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,0)};
        public Canvas Graph { get; }=new(){Height=22,Margin=new Thickness(0,1,0,3),ClipToBounds=true};
        public Queue<double?> History { get; }=new();
        public string Name { get; set; }="";
        public DateTime? LastSeenUtc { get; set; }
        public bool IsUnavailable { get; set; }
        public FanChannelView()
        {
            Container.Children.Add(Label);
            Container.Children.Add(Graph);
        }
    }

    private static void DrawMiniMetric(Canvas canvas,Queue<double?> values,Brush brush)
    {
        canvas.Children.Clear();
        int count=values.Count;
        if(count<2||canvas.ActualWidth<2||canvas.ActualHeight<2)return;

        // Enumerate the bounded queue directly. Converting it to an array every second
        // allocated one temporary array per fan channel without adding any value.
        double max=0;
        foreach(double? value in values)
        {
            if(value.HasValue&&double.IsFinite(value.Value))
                max=Math.Max(max,value.Value);
        }
        if(max<=0)return;

        Polyline? segment=null;
        int index=0;
        foreach(double? value in values)
        {
            if(!value.HasValue||!double.IsFinite(value.Value))
            {
                segment=null;
                index++;
                continue;
            }

            if(segment is null)
            {
                segment=new Polyline{Stroke=brush,StrokeThickness=1.5,Opacity=.9};
                canvas.Children.Add(segment);
            }

            double px=index/(double)Math.Max(1,count-1)*canvas.ActualWidth;
            double py=canvas.ActualHeight-Math.Clamp(value.Value/max,0,1)*canvas.ActualHeight;
            segment.Points.Add(new Point(px,py));
            index++;
        }
    }
    private async void UpdateProcesses()
    {
        if(_shutdownStarted||_processUpdatePending)return;
        _processUpdatePending=true;
        try
        {
            // Process enumeration and per-process CPU queries can block; keep them off the WPF dispatcher.
            var previousCpuTimes=new Dictionary<int,TimeSpan>(_procCpu);
            DateTime previousObservedAt=_lastProc;
            ProcessSnapshot snapshot=await Task.Run(
                ()=>CollectProcessSnapshot(previousCpuTimes,previousObservedAt));

            if(_shutdownStarted)return;
            _procCpu.Clear();
            foreach(var entry in snapshot.CpuTimes)
                _procCpu[entry.Key]=entry.Value;
            _lastProc=snapshot.ObservedAt;
            _gameRunning=snapshot.GameRunning;
            ProcessList.ItemsSource=snapshot.ActiveProcesses
                .OrderByDescending(process=>process.CpuPercent)
                .Take(6)
                .ToList();
        }
        catch(Exception ex)
        {
            Debug.WriteLine("Process monitor update failed: "+ex);
        }
        finally
        {
            _processUpdatePending=false;
        }
    }

    private static uint GetForegroundProcessId(IntPtr foregroundWindow)
    {
        if(foregroundWindow==IntPtr.Zero)return 0;
        GetWindowThreadProcessId(foregroundWindow,out uint processId);
        return processId;
    }

    private static ProcessSnapshot CollectProcessSnapshot(
        IReadOnlyDictionary<int,TimeSpan> previousCpuTimes,
        DateTime previousObservedAt)
    {
        DateTime now=DateTime.UtcNow;
        double elapsedSeconds=Math.Max((now-previousObservedAt).TotalSeconds,.1);
        Process[]? processes=null;
        try
        {
            processes=Process.GetProcesses();
            var currentCpuTimes=new Dictionary<int,TimeSpan>();
            var activeProcesses=new List<ProcRow>();
            IntPtr foregroundWindow=GetForegroundWindow();
            uint foregroundProcessId=foregroundWindow==IntPtr.Zero
                ?0
                :GetForegroundProcessId(foregroundWindow);
            bool gameRunning=false;

            foreach(var process in processes)
            {
                try
                {
                    int processId=process.Id;
                    string processName=process.ProcessName;
                    // Game-only means the recognized game is the foreground application,
                    // not merely running in the background while the user is in another app.
                    if(processId==(int)foregroundProcessId)
                    {
                        string? executablePath=null;
                        try { executablePath=process.MainModule?.FileName; }
                        catch { /* Access to the foreground process path can be denied. */ }

                        if(GameProcessDetector.IsForegroundGame(
                            processId,foregroundProcessId,processName,executablePath))
                            gameRunning=true;
                    }

                    TimeSpan totalCpuTime=process.TotalProcessorTime;
                    double cpuPercent=0;
                    if(previousCpuTimes.TryGetValue(processId,out var previousCpuTime))
                        cpuPercent=ProcessCpuCalculator.CalculatePercent(
                            totalCpuTime,previousCpuTime,elapsedSeconds,Environment.ProcessorCount);

                    currentCpuTimes[processId]=totalCpuTime;
                    if(double.IsFinite(cpuPercent)&&cpuPercent>0.15)
                        activeProcesses.Add(new ProcRow(processName,cpuPercent));
                }
                catch
                {
                    // Processes can exit or become inaccessible while the snapshot is being read.
                }
            }

            return new ProcessSnapshot(now,currentCpuTimes,activeProcesses,gameRunning);
        }
        finally
        {
            if(processes is not null)
            {
                foreach(var process in processes)
                {
                    try { process.Dispose(); }
                    catch(Exception ex) { Debug.WriteLine("Process handle cleanup failed: "+ex); }
                }
            }
        }
    }
    private static string FormatExtraSensors(
        IReadOnlyList<HardwareSensorSnapshot> sensors,
        HardwareType hardwareType,
        HardwareType? secondaryHardwareType=null,
        HardwareType? tertiaryHardwareType=null,
        HardwareType? quaternaryHardwareType=null)
    {
        // CPU diagnostics intentionally retain unavailable and failed readings. Hiding those
        // entries makes it impossible to distinguish an absent sensor from a failed read.
        bool isCpuDiagnostic=hardwareType==HardwareType.Cpu;
        var items=new List<string>(isCpuDiagnostic?64:8);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        int matchingCount=0;
        foreach(var sensor in sensors)
        {
            if(sensor.HardwareType!=hardwareType
                &&sensor.HardwareType!=secondaryHardwareType
                &&sensor.HardwareType!=tertiaryHardwareType
                &&sensor.HardwareType!=quaternaryHardwareType)
                continue;
            // CPU diagnostics intentionally include every sensor type so voltage, current,
            // frequency and other board telemetry are not silently omitted.
            if(!isCpuDiagnostic&&(sensor.UpdateFailed
                ||!sensor.Value.HasValue
                ||!float.IsFinite(sensor.Value.Value)
                ||sensor.SensorType is not (SensorType.Temperature or SensorType.Clock or SensorType.Power)))
                continue;

            matchingCount++;
            string unit=sensor.SensorType switch
            {
                SensorType.Temperature=>"°C",
                SensorType.Clock=>"МГц",
                SensorType.Power=>"Вт",
                SensorType.Load or SensorType.Control or SensorType.Level or SensorType.Humidity=>"%",
                SensorType.Fan=>"об/мин",
                _=>sensor.Unit
            };
            string reading=sensor.UpdateFailed
                ?"ошибка чтения"
                :sensor.Value.HasValue&&float.IsFinite(sensor.Value.Value)
                    ?$"{sensor.Value.Value:0.0} {unit}"
                    :"Н/Д";
            string item=isCpuDiagnostic
                ?$"{sensor.HardwareType} · {sensor.HardwareName} · {sensor.Name} [{sensor.SensorType}] = {reading} · ID: {sensor.MetricId}"
                :$"{sensor.Name}: {reading}";
            if(seen.Add(item))
                items.Add(item);
            // Keep the compact GPU summary bounded, but never truncate CPU/board diagnostics.
            // Sensor enumeration order is provider-dependent and must not hide later CPU channels.
            if(!isCpuDiagnostic&&items.Count==8)
                break;
        }

        if(isCpuDiagnostic)
        {
            string header=$"CPU/плата: датчиков для диагностики: {matchingCount}.";
            if(matchingCount>items.Count)
                header+=$" Показаны первые {items.Count}.";
            return items.Count>0
                ?header+Environment.NewLine+string.Join(Environment.NewLine,items)
                 :"Датчики CPU и вентиляторов платы не обнаружены.";
        }

        return items.Count>0
            ?string.Join(Environment.NewLine,items)
            :"Дополнительные датчики не предоставлены оборудованием.";
    }

    private static void UpdateTemperatureRing(System.Windows.Shapes.Path ring,float? temperature,ref float? previousTemperature)
    {
        if(!temperature.HasValue || !float.IsFinite(temperature.Value))
        {
            if(!previousTemperature.HasValue&&ring.Visibility==Visibility.Collapsed&&ring.Data is null)
                return;
            previousTemperature=null;
            ring.Data=null;
            ring.Visibility=Visibility.Collapsed;
            return;
        }

        // Sensor snapshots can be republished without a changed temperature. Keep the existing
        // geometry in that case instead of allocating a new WPF path on every dispatcher tick.
        if(previousTemperature.HasValue
            &&previousTemperature.Value.Equals(temperature.Value)
            &&ring.Visibility==Visibility.Visible)
            return;

        previousTemperature=temperature.Value;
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

    private void ResolveHistoryMetricIdsFromCatalog()
    {
        _cpuLoadMetricId??=FindStoredLoadMetric(HardwareType.Cpu,"CPU Total");
        _gpuLoadMetricId??=FindStoredLoadMetric(HardwareType.GpuNvidia,"GPU Core")
            ??FindStoredLoadMetric(HardwareType.GpuAmd,"GPU Core")
            ??FindStoredLoadMetric(HardwareType.GpuIntel,"GPU Core");
    }

    private string? FindStoredLoadMetric(HardwareType hardwareType,string preferredName)
    {
        string component=hardwareType.ToString();
        // The catalog can contain many historical sensors. A direct scan avoids creating
        // a filtered List on every persistent-history refresh.
        foreach(var definition in _knownSensorMetrics.Values)
        {
            if(string.Equals(definition.Component,component,StringComparison.Ordinal)
                &&string.Equals(definition.Unit,"%",StringComparison.Ordinal)
                &&string.Equals(definition.DisplayName,preferredName,StringComparison.OrdinalIgnoreCase))
                return definition.MetricId;
        }
        return null;
    }

    private async Task RefreshPersistentHistoryAsync()
    {
        var store=_telemetryStore;
        if(_historyRefreshRunning||!_telemetryStoreReady||store is null)return;
        _historyRefreshRunning=true;
        try
        {
            ResolveHistoryMetricIdsFromCatalog();
            DateTimeOffset toUtc=DateTimeOffset.UtcNow;
            DateTimeOffset fromUtc=toUtc.AddMinutes(-15);
            Task<IReadOnlyList<TelemetrySample>> cpuTask=_cpuLoadMetricId is { Length: > 0 } cpuId
                ?store.ReadSamplesAsync(cpuId,fromUtc,toUtc,_shutdownCancellation.Token)
                :Task.FromResult<IReadOnlyList<TelemetrySample>>(Array.Empty<TelemetrySample>());
            Task<IReadOnlyList<TelemetrySample>> gpuTask=_gpuLoadMetricId is { Length: > 0 } gpuId
                ?store.ReadSamplesAsync(gpuId,fromUtc,toUtc,_shutdownCancellation.Token)
                :Task.FromResult<IReadOnlyList<TelemetrySample>>(Array.Empty<TelemetrySample>());
            await Task.WhenAll(cpuTask,gpuTask);
            DrawPersistentHistory(cpuTask.Result,gpuTask.Result,fromUtc,toUtc);
        }
        catch(Exception ex)
        {
            Debug.WriteLine("Persistent graph refresh failed: "+ex);
            // Keep the last successfully rendered history visible during a transient read failure.
            // The next successful refresh replaces the cache and redraws the graph.
            if(!_shutdownStarted)
                HistoryCaption.Text=_hasCachedPersistentHistory
                    ?"История SQLite временно недоступна · показаны последние сохранённые данные"
                    :"История SQLite временно недоступна";
        }
        finally
        {
            _historyRefreshRunning=false;
        }
    }

    private void HistoryCanvas_SizeChanged(object sender,SizeChangedEventArgs e)
    {
        if(!_hasCachedPersistentHistory)return;
        DrawPersistentHistory(_cachedCpuHistorySamples,_cachedGpuHistorySamples,_cachedHistoryFromUtc,_cachedHistoryToUtc);
    }

    private void DrawPersistentHistory(
        IReadOnlyList<TelemetrySample> cpuSamples,
        IReadOnlyList<TelemetrySample> gpuSamples,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc)
    {
        _cachedCpuHistorySamples=cpuSamples;
        _cachedGpuHistorySamples=gpuSamples;
        _cachedHistoryFromUtc=fromUtc;
        _cachedHistoryToUtc=toUtc;
        _hasCachedPersistentHistory=true;
        HistoryCanvas.Children.Clear();
        if(HistoryCanvas.ActualWidth<10||HistoryCanvas.ActualHeight<4)return;
        double width=HistoryCanvas.ActualWidth,height=HistoryCanvas.ActualHeight;
        int availableCount=AddPersistentLine(cpuSamples,fromUtc,toUtc,width,height,Brushes.DeepSkyBlue)
            +AddPersistentLine(gpuSamples,fromUtc,toUtc,width,height,Brushes.MediumSpringGreen);
        HistoryCaption.Text=availableCount>0
            ?$"CPU / GPU · SQLite · {availableCount} точек за 15 мин"
            :"Ожидание данных истории SQLite…";
    }

    private int AddPersistentLine(
        IReadOnlyList<TelemetrySample> samples,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        double width,
        double height,
        Brush brush)
    {
        Polyline? segment=null;
        int availableCount=0;
        DateTimeOffset? previousTimestamp=null;
        double totalMilliseconds=Math.Max(1,(toUtc-fromUtc).TotalMilliseconds);
        foreach(var sample in samples)
        {
            if(!sample.Value.HasValue||!double.IsFinite(sample.Value.Value))
            {
                segment=null;
                previousTimestamp=sample.TimestampUtc;
                continue;
            }
            availableCount++;
            // Polling runs once per second. A larger gap can mean dropped batches or a paused poll;
            // do not draw a continuous line that implies measurements existed in between.
            if(previousTimestamp.HasValue
                &&sample.TimestampUtc-previousTimestamp.Value>TimeSpan.FromMilliseconds(2500))
                segment=null;
            previousTimestamp=sample.TimestampUtc;
            if(segment is null)
            {
                segment=new Polyline{Stroke=brush,StrokeThickness=1.6,Opacity=.9};
                HistoryCanvas.Children.Add(segment);
            }
            double x=Math.Clamp((sample.TimestampUtc-fromUtc).TotalMilliseconds/totalMilliseconds,0,1)*width;
            double y=height-Math.Clamp(sample.Value.Value,0,100)/100d*height;
            segment.Points.Add(new Point(x,y));
        }
        return availableCount;
    }

    private void DrawMiniHistories()
    {
        int count=Math.Min(120,_history.Count);
        int skip=_history.Count-count;
        DrawMiniHistory(CpuMiniHistory,_history,skip,count,true,Brushes.MediumPurple);
        DrawMiniHistory(GpuMiniHistory,_history,skip,count,false,Brushes.MediumPurple);
    }

    private static void DrawMiniHistory(
        Canvas canvas,
        Queue<(DateTime Time,double? Cpu,double? Gpu,double? CpuTemp,double? GpuTemp)> history,
        int skip,
        int count,
        bool cpu,
        Brush brush)
    {
        canvas.Children.Clear();
        if(count<2||canvas.ActualWidth<10||canvas.ActualHeight<4)return;
        double width=canvas.ActualWidth,height=canvas.ActualHeight;
        Polyline? segment=null;
        int index=0;
        int sourceIndex=0;
        foreach(var sample in history)
        {
            if(sourceIndex++<skip)continue;
            double? value=cpu?sample.CpuTemp:sample.GpuTemp;
            if(!value.HasValue||!double.IsFinite(value.Value))
            {
                segment=null;
                index++;
                continue;
            }

            if(segment is null)
            {
                segment=new Polyline{Stroke=brush,StrokeThickness=1.5,Opacity=.85};
                canvas.Children.Add(segment);
            }

            double x=index/(double)Math.Max(1,count-1)*width;
            double y=height-Math.Clamp(value.Value,0,100)/100d*height;
            segment.Points.Add(new Point(x,y));
            index++;
        }
    }
    private void AutoStart_Changed(object s,RoutedEventArgs e)
    {
        if(_changing)return;
        try
        {
            using var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run",true)
                ??throw new InvalidOperationException("Раздел автозапуска Windows недоступен.");
            if(AutoStartCheck.IsChecked==true)
            {
                string? executablePath=Environment.ProcessPath;
                if(string.IsNullOrWhiteSpace(executablePath))
                    throw new InvalidOperationException("Не удалось определить путь к исполняемому файлу.");
                key.SetValue("PCMonitorLite",$"\"{executablePath}\"");
            }
            else key.DeleteValue("PCMonitorLite",false);
        }
        catch(Exception ex)
        {
            // Keep the checkbox aligned with the actual registry state after a failed change.
            _changing=true;
            try { AutoStartCheck.IsChecked=IsAutoStartEnabled(); }
            finally { _changing=false; }
            StatusText.Text="Не удалось изменить автозапуск: "+ex.Message;
        }
    }

    private bool IsAutoStartEnabled()
    {
        try
        {
            const string runKeyPath=@"Software\Microsoft\Windows\CurrentVersion\Run";
            // Startup only needs read access unless an old executable path must be migrated.
            using var key=Registry.CurrentUser.OpenSubKey(runKeyPath,false);
            string? configuredCommand=key?.GetValue("PCMonitorLite") as string;
            if(string.IsNullOrWhiteSpace(configuredCommand))return false;

            string? executablePath=Environment.ProcessPath;
            if(string.IsNullOrWhiteSpace(executablePath))return false;

            // Migrate an existing autorun entry after the executable was renamed or moved.
            string configuredPath=configuredCommand.Trim().Trim('"');
            if(!string.Equals(configuredPath,executablePath,StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var writableKey=Registry.CurrentUser.OpenSubKey(runKeyPath,true);
                    writableKey?.SetValue("PCMonitorLite",$"\"{executablePath}\"");
                }
                catch(Exception migrationError)
                {
                    // The existing autorun entry is still enabled even if its optional path migration fails.
                    Debug.WriteLine("Auto-start path migration failed: "+migrationError);
                }
            }

            return true;
        }
        catch(Exception ex)
        {
            Debug.WriteLine("Auto-start status check failed: "+ex);
            return false;
        }
    }
    private void Opacity_Changed(object s,RoutedPropertyChangedEventArgs<double> e){_overlay?.SetOpacity(e.NewValue/100d);}
    private void Capture_Changed(object s,RoutedEventArgs e){ _overlay?.SetCaptureExclusion(HideCaptureCheck.IsChecked==true); }
    private static float? FindDataInGb(IReadOnlyList<HardwareSensorSnapshot> sensors,HardwareType hardwareType,string sensorName)
    {
        // LibreHardwareMonitor SmallData sensors report MB, while Data sensors report GB.
        // Normalize both paths to GB before the dashboard and overlay format the value.
        float? megabytes=Find(sensors,hardwareType,SensorType.SmallData,sensorName);
        if(megabytes.HasValue)return megabytes.Value/1024f;
        return Find(sensors,hardwareType,SensorType.Data,sensorName);
    }

    private static HardwareSensorSnapshot? FindSensor(
        IReadOnlyList<HardwareSensorSnapshot> sensors,
        HardwareType hardwareType,
        SensorType sensorType,
        string? name=null)
    {
        HardwareSensorSnapshot? firstMatch=null;
        foreach(var sensor in sensors)
        {
            if(sensor.HardwareType!=hardwareType
                ||sensor.SensorType!=sensorType
                ||sensor.UpdateFailed
                ||!sensor.Value.HasValue
                ||!float.IsFinite(sensor.Value.Value))
                continue;
            firstMatch??=sensor;
            if(name is null||sensor.Name.Equals(name,StringComparison.OrdinalIgnoreCase))
                return sensor;
        }
        return name is null?firstMatch:null;
    }

    private static HardwareSensorSnapshot? FindDataSensor(
        IReadOnlyList<HardwareSensorSnapshot> sensors,
        HardwareType hardwareType,
        string sensorName)
        =>FindSensor(sensors,hardwareType,SensorType.SmallData,sensorName)
            ??FindSensor(sensors,hardwareType,SensorType.Data,sensorName);

    private static float? GetDataInGb(HardwareSensorSnapshot? sensor)
    {
        if(sensor?.Value is not float value||!float.IsFinite(value))return null;
        return sensor.SensorType==SensorType.SmallData?value/1024f:value;
    }
    private static HardwareSensorSnapshot? FindSensorForMetricId(IReadOnlyList<HardwareSensorSnapshot> sensors,HardwareType hardwareType,SensorType sensorType,string? preferredName=null)
    {
        HardwareSensorSnapshot? firstMatch=null;
        foreach(var sensor in sensors)
        {
            if(sensor.HardwareType!=hardwareType
                ||sensor.SensorType!=sensorType
                ||sensor.UpdateFailed
                ||!sensor.Value.HasValue
                ||!float.IsFinite(sensor.Value.Value))
                continue;
            firstMatch??=sensor;
            if(preferredName is null
                ||sensor.Name.Equals(preferredName,StringComparison.OrdinalIgnoreCase))
                return sensor;
        }
        return preferredName is null?firstMatch:null;
    }
    private static float? Find(IReadOnlyList<HardwareSensorSnapshot> sensors,HardwareType hardwareType,SensorType sensorType,string? name=null)
    {
        HardwareSensorSnapshot? firstMatch=null;
        foreach(var sensor in sensors)
        {
            if(sensor.HardwareType!=hardwareType
                ||sensor.SensorType!=sensorType
                ||sensor.UpdateFailed
                ||!sensor.Value.HasValue
                ||!float.IsFinite(sensor.Value.Value))
                continue;
            firstMatch??=sensor;
            if(name is null||sensor.Name.Equals(name,StringComparison.OrdinalIgnoreCase))
                return sensor.Value;
        }
        return name is null?firstMatch?.Value:null;
    }
    private static string FmtCapacity(double gigabytes)=>gigabytes>=1024?$"{gigabytes/1024:0.00} ТБ":$"{gigabytes:0.0} ГБ";
    private static string Fmt(float? x)=>x.HasValue?$"{x:0}%":"Н/Д"; private static string FmtTemp(float? x)=>x.HasValue?$"{x:0}°C":"Н/Д"; private static string FmtClock(float? x)=>x.HasValue?$"{x/1000:0.00} ГГц":"Н/Д"; private static string FmtPower(float? x)=>x.HasValue?$"{x:0.0} Вт":"Н/Д"; private static string FmtData(float? x)=>x.HasValue?$"{x:0.0} ГБ":"Н/Д";
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if(e.Cancel||_allowClose)return;

        e.Cancel=true;
        if(_shutdownStarted)return;
        _shutdownStarted=true;
        var shutdownClock=Stopwatch.StartNew();

        TimeSpan RemainingShutdownTime()
            =>TimeSpan.FromSeconds(Math.Max(0,10-shutdownClock.Elapsed.TotalSeconds));

        async Task WaitForShutdownTaskAsync(Task? task,string operation,TimeSpan maximumWait)
        {
            if(task is null||task.IsCompleted)
            {
                if(task is not null)
                {
                    try { await task; }
                    catch(Exception ex) { Debug.WriteLine(operation+" failed: "+ex); }
                }
                return;
            }

            TimeSpan allowance=RemainingShutdownTime();
            if(allowance>maximumWait)allowance=maximumWait;
            if(allowance<=TimeSpan.Zero)
            {
                Debug.WriteLine(operation+" skipped because the shutdown time budget is exhausted.");
                return;
            }

            try { await task.WaitAsync(allowance); }
            catch(TimeoutException) { Debug.WriteLine(operation+" exceeded its shutdown wait budget."); }
            catch(Exception ex) { Debug.WriteLine(operation+" failed: "+ex); }
        }

        _timer.Stop();
        _processTimer.Stop();
        _retentionTimer.Stop();
        _historyRefreshTimer.Stop();
        _telemetryRetryTimer.Stop();
        _shutdownCancellation.Cancel();
        _telemetryInitializationCancellation.Cancel();

        try
        {
            var h=new WindowInteropHelper(this).Handle;
            if(h!=IntPtr.Zero)UnregisterHotKey(h,HotkeyId);
            _source?.RemoveHook(WndProc);
        }
        catch(Exception ex)
        {
            Debug.WriteLine("Hotkey shutdown failed: "+ex);
        }

        try
        {
            await _hardwareMonitor.StopAsync(TimeSpan.FromSeconds(2));
        }
        catch(TimeoutException)
        {
            Debug.WriteLine("Hardware monitor did not stop within two seconds; it will close its own LibreHardwareMonitor instance when the active poll returns. No concurrent Close call will be made.");
        }
        catch(Exception ex)
        {
            Debug.WriteLine("Hardware monitor shutdown failed: "+ex);
        }

        try
        {
            _overlay?.Close();
        }
        catch(Exception ex)
        {
            Debug.WriteLine("Overlay shutdown failed: "+ex);
        }

        // Reserve at most two seconds for tasks that may still be using the store.
        await WaitForShutdownTaskAsync(_telemetryInitializationTask,"Telemetry initialization",TimeSpan.FromMilliseconds(500));
        await WaitForShutdownTaskAsync(_historyRefreshTask,"Persistent history refresh",TimeSpan.FromMilliseconds(500));
        await WaitForShutdownTaskAsync(_retentionCleanupTask,"Telemetry retention cleanup",TimeSpan.FromMilliseconds(500));
        await WaitForShutdownTaskAsync(_telemetryRecoveryTask,"Telemetry recovery",TimeSpan.FromMilliseconds(500));
        await WaitForShutdownTaskAsync(_networkPingTask,"Network ping",TimeSpan.FromMilliseconds(700));
        await WaitForShutdownTaskAsync(_systemDriveRefreshTask,"System drive refresh",TimeSpan.FromMilliseconds(500));

        bool writerStopped=true;
        if(_telemetryWriter is not null)
        {
            TimeSpan remaining=RemainingShutdownTime();
            TimeSpan emergencyBudget=TimeSpan.FromSeconds(3);
            TimeSpan gracefulBudget=remaining>emergencyBudget
                ?remaining-emergencyBudget
                :TimeSpan.Zero;
            if(gracefulBudget>TimeSpan.FromSeconds(5))
                gracefulBudget=TimeSpan.FromSeconds(5);
            remaining=RemainingShutdownTime();
            if(emergencyBudget>remaining-gracefulBudget)
                emergencyBudget=remaining>gracefulBudget?remaining-gracefulBudget:TimeSpan.Zero;

            try
            {
                var result=await _telemetryWriter.ShutdownAsync(gracefulBudget,emergencyBudget);
                writerStopped=result.WorkerStopped;
                if(!result.GracefulDrainCompleted)
                {
                    Debug.WriteLine(
                        $"Telemetry writer used emergency shutdown. Spool completed: {result.EmergencySpoolCompleted}; " +
                        $"worker stopped: {result.WorkerStopped}; batches handled: {result.EmergencySpoolBatchCount}; " +
                        $"failed samples: {result.FailedSampleCount}; error: {_telemetryWriter.LastError}");
                }
            }
            catch(Exception ex)
            {
                writerStopped=_telemetryWriter.IsWorkerStopped;
                Debug.WriteLine("Telemetry writer shutdown failed: "+ex);
            }
        }

        bool otherStoreTasksStopped=
            (_telemetryInitializationTask?.IsCompleted??true)
            &&(_historyRefreshTask?.IsCompleted??true)
            &&(_retentionCleanupTask?.IsCompleted??true)
            &&(_telemetryRecoveryTask?.IsCompleted??true);

        if(_telemetryStore is not null&&writerStopped&&otherStoreTasksStopped)
        {
            try
            {
                // Dispose only after every known store user has stopped.
                await _telemetryStore.DisposeAsync().AsTask().WaitAsync(RemainingShutdownTime());
            }
            catch(TimeoutException)
            {
                Debug.WriteLine("Telemetry store disposal exceeded the remaining shutdown budget; leaving it to process teardown.");
            }
            catch(Exception ex)
            {
                Debug.WriteLine("Telemetry store shutdown failed: "+ex);
            }
        }
        else if(_telemetryStore is not null)
        {
            Debug.WriteLine("Telemetry store was not disposed because a background operation may still be using it.");
        }

        _allowClose=true;
        Close();
    }
    private sealed record SystemDriveSnapshot(bool Available,string Name,long TotalBytes,long FreeBytes,DateTime ObservedAt,string? Error);
    private sealed record ProcessSnapshot(DateTime ObservedAt,Dictionary<int,TimeSpan> CpuTimes,List<ProcRow> ActiveProcesses,bool GameRunning);
    private sealed record ProcRow(string Name,double CpuPercent)
    {
        public string Cpu=>$"CPU {CpuPercent:0.0}%";
    }
    private sealed record NetworkAdapterOption(string Id,string Name);
    private sealed record NetworkSnapshot(DateTime ObservedAt,string? AdapterId,long BytesReceived,long BytesSent,IPAddress? Gateway,IReadOnlyList<NetworkAdapterOption>? AdapterOptions);
    private sealed record PingResult(string DisplayText,double? RoundtripTimeMs,TelemetryValueStatus Status);
}
