using System.Diagnostics;
using LibreHardwareMonitor.Hardware;

namespace PCMonitorLite.Hardware;

internal sealed record HardwareSensorSnapshot(
    string MetricId,
    HardwareType HardwareType,
    string HardwareName,
    string Name,
    SensorType SensorType,
    string Unit,
    float? Value,
    bool UpdateFailed);

internal sealed record HardwareMonitorSnapshot(
    DateTimeOffset ObservedAt,
    IReadOnlyList<HardwareSensorSnapshot> Sensors,
    int FailedHardwareCount,
    string? Error,
    bool EnumerationIncomplete = false);

/// <summary>
/// Owns LibreHardwareMonitor on one dedicated worker thread. No live hardware or sensor
/// objects leave this service; the UI receives immutable value snapshots only.
/// </summary>
internal sealed class HardwareMonitorService
{
    private static readonly TimeSpan PollInterval=TimeSpan.FromSeconds(1);
    private readonly object _snapshotSync=new();
    private Computer? _computer;
    private readonly HardwareUpdateRetryPolicy<IHardware> _retryPolicy=new();
    private CancellationTokenSource? _shutdown;
    private Task? _workerTask;
    private HardwareMonitorSnapshot? _latestSnapshot;

    public HardwareMonitorSnapshot? LatestSnapshot
    {
        get
        {
            lock(_snapshotSync)return _latestSnapshot;
        }
    }

    public void Start()
    {
        if(_workerTask is not null)
            throw new InvalidOperationException("Hardware monitor has already been started.");

        _shutdown=new CancellationTokenSource();
        CancellationToken token=_shutdown.Token;
        _workerTask=Task.Factory.StartNew(
            ()=>RunLoop(token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        _shutdown?.Cancel();
        if(_workerTask is not null)
            await _workerTask.WaitAsync(timeout);
    }

    private void RunLoop(CancellationToken cancellationToken)
    {
        int consecutiveSessionFailures=0;

        while(!cancellationToken.IsCancellationRequested)
        {
            bool sessionFailed=false;
            try
            {
                // A close request may arrive before this dedicated worker is scheduled.
                if(cancellationToken.IsCancellationRequested)
                    break;

                // Construct and use each Computer instance exclusively on this worker.
                _computer=new Computer
                {
                    IsCpuEnabled=true,
                    IsGpuEnabled=true,
                    IsMemoryEnabled=true,
                    IsStorageEnabled=true,
                    IsNetworkEnabled=true
                };

                // Do not initialize hardware after shutdown has already been requested.
                if(cancellationToken.IsCancellationRequested)
                    break;

                _computer.Open();

                // Initialize motherboard/Super I/O sensors only after core hardware groups are
                // already running. A board-controller failure must never take CPU/GPU telemetry down.
                // Skip this optional work if shutdown was requested while core groups were opening.
                if(!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        _computer.IsMotherboardEnabled=true;
                    }
                    catch(Exception motherboardInitializationError)
                    {
                        Debug.WriteLine(
                            "Motherboard sensor initialization failed; continuing without motherboard sensors. "
                            +motherboardInitializationError);

                        // Disabling the optional category is itself a library operation and may
                        // also fail on a partially initialized controller. That secondary failure
                        // must not restart the otherwise healthy core monitoring session.
                        try
                        {
                            _computer.IsMotherboardEnabled=false;
                        }
                        catch(Exception motherboardDisableError)
                        {
                            Debug.WriteLine(
                                "Could not explicitly disable the failed motherboard sensor category; "
                                +"continuing with core hardware monitoring. "+motherboardDisableError);
                        }
                    }
                }

                while(!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        PollHardware();
                        consecutiveSessionFailures=0;
                    }
                    catch(Exception ex)
                    {
                        // A failure outside the per-device retry boundary means the monitoring
                        // session itself is unhealthy. Recreate Computer with bounded backoff
                        // instead of hammering the same broken session every second.
                        Debug.WriteLine("Hardware polling session failed: "+ex);
                        throw;
                    }

                    // Wait after each completed poll. Slow hardware must never cause a catch-up
                    // loop or overlapping updates that could increase system load.
                    if(cancellationToken.WaitHandle.WaitOne(PollInterval))
                        break;
                }
            }
            catch(Exception ex)
            {
                sessionFailed=true;
                consecutiveSessionFailures++;
                TimeSpan retryDelay=HardwareUpdateRetryPolicy<object>.CalculateDelay(consecutiveSessionFailures);
                Debug.WriteLine(
                    $"Hardware monitor session failed. Retry scheduled in {retryDelay.TotalSeconds:0} seconds. {ex}");
                Publish(new HardwareMonitorSnapshot(
                    DateTimeOffset.UtcNow,
                    Array.Empty<HardwareSensorSnapshot>(),
                    0,
                    "Аппаратный мониторинг перезапустится после ошибки: "+ex.Message));
            }
            finally
            {
                // Close is deliberately executed by the same worker that owns Open/Update.
                // Even a partially opened instance is closed before a new attempt.
                try
                {
                    _computer?.Close();
                }
                catch(Exception ex)
                {
                    Debug.WriteLine("Hardware monitor close failed: "+ex);
                }
                finally
                {
                    _computer=null;
                }
            }

            if(cancellationToken.IsCancellationRequested)
                break;

            if(sessionFailed)
            {
                TimeSpan retryDelay=HardwareUpdateRetryPolicy<object>.CalculateDelay(consecutiveSessionFailures);
                if(cancellationToken.WaitHandle.WaitOne(retryDelay))
                    break;
            }
        }
    }

    private void PollHardware()
    {
        var computer=_computer??throw new InvalidOperationException("Hardware monitor is not initialized.");
        var parentByHardware=new Dictionary<IHardware,IHardware?>(32,ReferenceEqualityComparer.Instance);
        var hardware=new List<IHardware>(32);
        bool hardwareEnumerationComplete=EnumerateHardwareSnapshot(
            ()=>computer.Hardware,
            null,
            parentByHardware,
            hardware);

        // A partial hardware tree must not evict retry state for devices whose
        // parent collection could not be enumerated in this poll.
        SafeEnumeration.RetainOnlyIfComplete(_retryPolicy,hardware,hardwareEnumerationComplete);

        var visitor=new UpdateVisitor(_retryPolicy,DateTimeOffset.UtcNow);
        foreach(var device in hardware)
        {
            IHardware? parent=parentByHardware[device];
            if(parent is not null&&visitor.FailedHardware.Contains(parent))
                visitor.MarkFailed(device);
            else
                visitor.VisitHardware(device);
        }

        var sensors=new List<HardwareSensorSnapshot>(128);
        bool sensorEnumerationComplete=CollectSensors(hardware,visitor.FailedHardware,sensors);
        Publish(new HardwareMonitorSnapshot(
            DateTimeOffset.UtcNow,
            Array.AsReadOnly(sensors.ToArray()),
            visitor.FailedHardware.Count,
            null,
            !hardwareEnumerationComplete||!sensorEnumerationComplete));
    }

    private void Publish(HardwareMonitorSnapshot snapshot)
    {
        lock(_snapshotSync)_latestSnapshot=snapshot;
    }

    private static bool EnumerateHardwareSnapshot(
        Func<IEnumerable<IHardware>> getHardware,
        IHardware? parent,
        IDictionary<IHardware,IHardware?> parentByHardware,
        ICollection<IHardware> destination)
    {
        bool childrenComplete=true;
        SafeEnumerationStatus status=SafeEnumeration.ForEach(getHardware,device=>
        {
            parentByHardware[device]=parent;
            destination.Add(device);
            if(!EnumerateHardwareSnapshot(
                ()=>device.SubHardware,
                device,
                parentByHardware,
                destination))
                childrenComplete=false;
        });

        if(!status.IsComplete)
            Debug.WriteLine("Hardware collection could not be enumerated completely: "+status.Error);

        return status.IsComplete&&childrenComplete;
    }

    private static bool CollectSensors(
        IReadOnlyList<IHardware> hardware,
        IReadOnlySet<IHardware> failedHardware,
        ICollection<HardwareSensorSnapshot> destination)
    {
        bool complete=true;
        foreach(var device in hardware)
        {
            bool failed=failedHardware.Contains(device);
            SafeEnumerationStatus status=SafeEnumeration.ForEach(()=>device.Sensors,sensor=>
            {
                try
                {
                    string metricId=sensor.Identifier.ToString();
                    string sensorName=sensor.Name;
                    SensorType sensorType=sensor.SensorType;
                    float? value=null;
                    bool sensorUpdateFailed=failed;
                    if(!failed)
                    {
                        try
                        {
                            value=sensor.Value;
                            if(value.HasValue&&!HardwareSensorValueValidator.IsValid(sensorType,value.Value))
                            {
                                sensorUpdateFailed=true;
                                Debug.WriteLine($"Sensor '{sensorName}' returned an invalid {sensorType} value: {value.Value}.");
                                value=null;
                            }
                        }
                        catch(Exception ex)
                        {
                            sensorUpdateFailed=true;
                            Debug.WriteLine($"Reading sensor '{sensorName}' failed: {ex}");
                        }
                    }

                    destination.Add(new HardwareSensorSnapshot(
                        metricId,
                        device.HardwareType,
                        device.Name,
                        sensorName,
                        sensorType,
                        GetUnit(sensorType),
                        value,
                        sensorUpdateFailed));
                }
                catch(Exception ex)
                {
                    complete=false;
                    Debug.WriteLine("Hardware sensor metadata snapshot failed: "+ex);
                }
            });

            if(!status.IsComplete)
            {
                complete=false;
                Debug.WriteLine("A hardware sensor collection could not be enumerated completely: "+status.Error);
            }
        }

        return complete;
    }

    private static string GetUnit(SensorType sensorType)
    {
        return sensorType switch
        {
            SensorType.Temperature=>"°C",
            SensorType.Load or SensorType.Control or SensorType.Level or SensorType.Humidity=>"%",
            SensorType.Clock=>"MHz",
            SensorType.Frequency=>"Hz",
            SensorType.Power=>"W",
            SensorType.Fan=>"RPM",
            SensorType.Voltage=>"V",
            SensorType.Current=>"A",
            SensorType.Flow=>"L/h",
            SensorType.Factor=>"1",
            SensorType.Data=>"GB",
            SensorType.SmallData=>"MB",
            SensorType.Throughput=>"B/s",
            SensorType.TimeSpan=>"s",
            SensorType.Energy=>"mWh",
            SensorType.Noise=>"dBA",
            SensorType.Conductivity=>"µS/cm",
            _=>string.Empty
        };
    }
}

internal sealed class UpdateVisitor:IVisitor
{
    private readonly HardwareUpdateRetryPolicy<IHardware> _retryPolicy;
    private readonly DateTimeOffset _nowUtc;

    public UpdateVisitor(HardwareUpdateRetryPolicy<IHardware> retryPolicy,DateTimeOffset nowUtc)
    {
        _retryPolicy=retryPolicy??throw new ArgumentNullException(nameof(retryPolicy));
        _nowUtc=nowUtc;
    }

    public HashSet<IHardware> FailedHardware { get; }=new(ReferenceEqualityComparer.Instance);
    public void VisitComputer(IComputer computer)=>computer.Traverse(this);

    public void MarkFailed(IHardware hardware)=>FailedHardware.Add(hardware);

    // Hardware tree traversal is performed from the safely materialized snapshot.
    // This method updates one device only and never enumerates child collections.
    public void VisitHardware(IHardware hardware)
    {
        if(!_retryPolicy.ShouldAttempt(hardware,_nowUtc))
        {
            FailedHardware.Add(hardware);
            return;
        }

        try
        {
            hardware.Update();
            _retryPolicy.RecordSuccess(hardware);
        }
        catch(Exception ex)
        {
            TimeSpan retryDelay=_retryPolicy.RecordFailure(hardware,_nowUtc);
            FailedHardware.Add(hardware);
            Debug.WriteLine(
                $"Hardware update failed. Retry scheduled in {retryDelay.TotalSeconds:0} seconds. {ex}");
        }
    }

    public void VisitSensor(ISensor sensor){}
    public void VisitParameter(IParameter parameter){}
}


/// <summary>
/// Rejects finite but physically invalid values before they can reach the dashboard or telemetry store.
/// Units that can legitimately be signed (for example temperature, voltage, and current) are left unrestricted.
/// </summary>
public static class HardwareSensorValueValidator
{
    public static bool IsValid(SensorType sensorType, float value)
    {
        if (!float.IsFinite(value))
            return false;

        return sensorType switch
        {
            SensorType.Load or SensorType.Control or SensorType.Level or SensorType.Humidity
                => value is >= 0f and <= 100f,
            SensorType.Clock or SensorType.Frequency or SensorType.Data or SensorType.SmallData or SensorType.Fan
                => value >= 0f,
            _ => true
        };
    }
}
