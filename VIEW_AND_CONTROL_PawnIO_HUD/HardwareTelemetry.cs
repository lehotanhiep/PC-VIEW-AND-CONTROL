using System.Diagnostics;
using System.Management;
using System.Net.NetworkInformation;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;

namespace CleanFanControl;

public sealed class SensorConfig
{
    public bool Motherboard { get; set; } = true;
    public bool Cpu { get; set; } = true;
    public bool Gpu { get; set; } = true;
    public bool Storage { get; set; } = true;
    public bool ExcludeUsbStorage { get; set; } = true;
    public int StorageIntervalSec { get; set; } = 15;
    public bool Controller { get; set; } = true;
    public bool Memory { get; set; } = true;
    public bool Psu { get; set; } = true;
    public bool Battery { get; set; } = true;

    public string PreferredGpuId { get; set; } = "";
    public string PreferredStorageId { get; set; } = "";
}

public sealed record HardwareReading(
    string HardwareName,
    string HardwareType,
    string SensorName,
    string SensorType,
    string Identifier,
    float? Value,
    float? Min,
    float? Max
);

public sealed class HardwareTelemetry : IDisposable
{
    private Computer _computer;
    private readonly object _lock = new();
    private readonly Dictionary<string, IControl> _fanControls = new();
    private PerformanceCounter? _diskTimeCounter;
    private PerformanceCounter? _diskReadCounter;
    private PerformanceCounter? _diskWriteCounter;
    private long _lastBytesReceived;
    private long _lastBytesSent;
    private DateTime _lastNetTime = DateTime.UtcNow;
    private DateTime _lastStoragePollTime = DateTime.MinValue;
    private SensorConfig _config;
    private readonly string _configPath;

    public SensorConfig Config
    {
        get { lock (_lock) return _config; }
    }

    public HardwareTelemetry()
    {
        _configPath = AppConfigPaths.SensorSettingsPath;
        Diag.Log("telemetry: khởi tạo");
        _config = LoadConfig();
        _computer = CreateAndOpenComputer(_config);

        try
        {
            _diskTimeCounter = new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total", true);
            _diskReadCounter = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total", true);
            _diskWriteCounter = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total", true);
            _diskTimeCounter.NextValue();
            _diskReadCounter.NextValue();
            _diskWriteCounter.NextValue();
        }
        catch
        {
            _diskTimeCounter = null;
            _diskReadCounter = null;
            _diskWriteCounter = null;
        }

        (_lastBytesReceived, _lastBytesSent) = GetTotalNetworkBytes();
        Diag.Log("telemetry: sẵn sàng");
    }

    private SensorConfig LoadConfig()
    {
        try
        {
            string? pathToRead = File.Exists(_configPath) ? _configPath
                : (File.Exists(AppConfigPaths.LegacySensorSettingsPath) ? AppConfigPaths.LegacySensorSettingsPath : null);
            if (pathToRead != null)
            {
                var json = File.ReadAllText(pathToRead);
                var loaded = JsonSerializer.Deserialize<SensorConfig>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
                if (loaded != null)
                {
                    if (!File.Exists(_configPath)) SaveConfig(loaded);
                    return loaded;
                }
            }
        }
        catch { }
        return new SensorConfig();
    }

    private void SaveConfig(SensorConfig cfg)
    {
        try
        {
            var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_configPath, json);
            try { File.WriteAllText(AppConfigPaths.LegacySensorSettingsPath, json); } catch { }
        }
        catch { }
    }

    private static Computer CreateAndOpenComputer(SensorConfig cfg)
    {
        var comp = new Computer
        {
            IsCpuEnabled = cfg.Cpu,
            IsGpuEnabled = cfg.Gpu,
            IsMemoryEnabled = cfg.Memory,
            IsMotherboardEnabled = cfg.Motherboard,
            IsControllerEnabled = cfg.Controller,
            IsStorageEnabled = cfg.Storage,
            IsPsuEnabled = cfg.Psu,
            IsBatteryEnabled = cfg.Battery,
            IsNetworkEnabled = true
        };
        try { comp.Open(); }
        catch (Exception ex)
        {
            Diag.Log("Computer.Open lỗi, thử lại không có Storage: " + ex);
            try { comp.Close(); } catch { }
            comp.IsStorageEnabled = false;
            comp.Open();
        }
        Diag.Log($"Computer.Open xong, {comp.Hardware.Count} thiết bị");

        foreach (var hw in comp.Hardware)
        {
            UpdateHardwareRecursive(hw);
        }
        return comp;
    }

    public void ApplySensorConfig(SensorConfig newConfig)
    {
        lock (_lock)
        {
            newConfig.StorageIntervalSec = Math.Clamp(newConfig.StorageIntervalSec, 1, 300);
            bool needsReopen =
                _config.Cpu != newConfig.Cpu ||
                _config.Gpu != newConfig.Gpu ||
                _config.Memory != newConfig.Memory ||
                _config.Motherboard != newConfig.Motherboard ||
                _config.Controller != newConfig.Controller ||
                _config.Storage != newConfig.Storage ||
                _config.Psu != newConfig.Psu ||
                _config.Battery != newConfig.Battery;

            _config = newConfig;
            SaveConfig(newConfig);

            if (needsReopen)
            {
                ReinitializeHardwareInternal();
            }
            else
            {
                _lastStoragePollTime = DateTime.MinValue;
            }
        }
    }

    public void ReinitializeHardware()
    {
        lock (_lock)
        {
            ReinitializeHardwareInternal();
        }
    }

    private void ReinitializeHardwareInternal()
    {
        try
        {
            foreach (var ctrl in _fanControls.Values)
            {
                try { ctrl.SetDefault(); } catch { }
            }
            _fanControls.Clear();
            _computer.Close();
        }
        catch { }

        _lastStoragePollTime = DateTime.MinValue;
        _computer = CreateAndOpenComputer(_config);
    }

    private sealed class GpuCandidate
    {
        public string Id = "";
        public string Name = "";
        public int Priority;
        public float Load;
        public float D3dLoad;
        public float Temp;
        public float HotspotTemp;
        public float MemTemp;
        public float Power;
        public float CoreClock;
        public float MemClock;
        public float FanRpm;
        public float FanPercent;
        public float VramUsedMB;
        public float VramTotalMB;
    }

    private sealed class StorageCandidate
    {
        public string Id = "";
        public string Name = "";
        public float Temp;
        public float Load;
        public float ReadMBs;
        public float WriteMBs;
        public float UsedSpace;
        public bool IsUsb;
    }

    /// <summary>Xuất toàn bộ phần cứng + cảm biến LibreHardwareMonitor thấy được ra file txt để chẩn đoán.</summary>
    public string DumpAllHardware()
    {
        lock (_lock)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"Admin: {IsRunningAsAdmin()}");
            var pawn = PawnIoHelper.GetStatus();
            sb.AppendLine($"PawnIO installed={pawn.installed} running={pawn.running} version={pawn.version}");
            sb.AppendLine($"LHM: {typeof(Computer).Assembly.GetName().Version}");
            sb.AppendLine($"Config: {JsonSerializer.Serialize(_config)}");
            sb.AppendLine();
            foreach (var hw in _computer.Hardware) DumpHw(hw, sb, 0);
            sb.AppendLine();
            sb.AppendLine("=== Report (LHM) ===");
            try { sb.AppendLine(_computer.GetReport()); } catch (Exception ex) { sb.AppendLine("GetReport lỗi: " + ex.Message); }

            sb.AppendLine();
            sb.AppendLine("=== Windows storage ===");
            sb.Append(WindowsStorageInfo.DescribeDiskDrives());
            foreach (var d in WindowsStorageInfo.Read())
                sb.AppendLine($"MSFT_PhysicalDisk id={d.DeviceId} | {d.Name} | media={d.Media} | bus={d.Bus} | temp={(d.Temp.HasValue ? d.Temp.Value.ToString("0.#") : "NULL")} | health={d.Health}");

            sb.AppendLine();
            sb.AppendLine("=== ADL PMLog raw (chỉ số:giá trị) ===");
            foreach (var hw in _computer.Hardware.Where(h => h.HardwareType == HardwareType.GpuAmd))
            {
                int idx = AdlPmLog.ParseIndex(hw.Identifier.ToString());
                sb.AppendLine($"{hw.Name} (adapter {idx}): {AdlPmLog.DumpRaw(idx)}");
            }

            string path = Path.Combine(AppContext.BaseDirectory, "hardware_dump.txt");
            File.WriteAllText(path, sb.ToString());
            return path;
        }
    }

    private static void DumpHw(IHardware hw, System.Text.StringBuilder sb, int depth)
    {
        try { hw.Update(); } catch { }
        string pad = new string(' ', depth * 2);
        sb.AppendLine($"{pad}[{hw.HardwareType}] {hw.Name}  ({hw.Identifier})  sensors={hw.Sensors.Length}");
        foreach (var s in hw.Sensors)
            sb.AppendLine($"{pad}    {s.SensorType,-12} {s.Name,-28} = {(s.Value.HasValue ? s.Value.Value.ToString("0.##") : "NULL")}   {s.Identifier}");
        foreach (var sub in hw.SubHardware) DumpHw(sub, sb, depth + 1);
    }

    public IReadOnlyList<HardwareReading> ReadAllHardwareReadings()
    {
        lock (_lock)
        {
            var list = new List<HardwareReading>();
            foreach (var hw in _computer.Hardware)
            {
                CollectRawReadingsRecursive(hw, list);
            }
            return list;
        }
    }

    private static void CollectRawReadingsRecursive(IHardware hw, List<HardwareReading> list)
    {
        try { hw.Update(); } catch { }

        foreach (var s in hw.Sensors)
        {
            list.Add(new HardwareReading(
                HardwareName: hw.Name,
                HardwareType: hw.HardwareType.ToString(),
                SensorName: s.Name,
                SensorType: s.SensorType.ToString(),
                Identifier: s.Identifier.ToString(),
                Value: s.Value,
                Min: s.Min,
                Max: s.Max
            ));
        }

        foreach (var sub in hw.SubHardware)
        {
            CollectRawReadingsRecursive(sub, list);
        }
    }

    public object ReadSnapshot()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            int intervalMs = Math.Max(1000, _config.StorageIntervalSec * 1000);
            bool pollStorage = (now - _lastStoragePollTime).TotalMilliseconds >= intervalMs;
            if (pollStorage)
            {
                _lastStoragePollTime = now;
                RefreshWmiDisksAsync();
            }

            string cpuName = "CPU";
            float cpuLoad = 0, cpuTemp = 0, cpuPower = 0, cpuClock = 0;

            var gpuCandidates = new List<GpuCandidate>();
            var storageCandidates = new List<StorageCandidate>();

            float ramLoad = 0, ramUsed = 0, ramAvail = 0;

            var tempSensors = new List<object>();
            var fanControls = new List<object>();
            var fanSpeeds = new List<object>();
            var allReadings = new List<HardwareReading>();

            _fanControls.Clear();

            foreach (var hw in _computer.Hardware)
            {
                bool isUsbStorage = hw.HardwareType == HardwareType.Storage &&
                    (hw.Identifier.ToString().Contains("usb", StringComparison.OrdinalIgnoreCase) ||
                     hw.Name.Contains("USB", StringComparison.OrdinalIgnoreCase));

                if (isUsbStorage && _config.ExcludeUsbStorage)
                    continue;

                if (hw.HardwareType != HardwareType.Storage || pollStorage)
                {
                    UpdateHardwareRecursive(hw);
                }

                GpuCandidate? gpuCand = null;
                if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                {
                    int prio = hw.HardwareType == HardwareType.GpuNvidia ? 3 :
                               hw.HardwareType == HardwareType.GpuAmd ? 2 : 1;
                    gpuCand = new GpuCandidate
                    {
                        Id = hw.Identifier.ToString(),
                        Name = hw.Name,
                        Priority = prio
                    };
                    gpuCandidates.Add(gpuCand);
                }

                StorageCandidate? storageCand = null;
                if (hw.HardwareType == HardwareType.Storage)
                {
                    storageCand = new StorageCandidate
                    {
                        Id = hw.Identifier.ToString(),
                        Name = hw.Name,
                        IsUsb = isUsbStorage
                    };
                    storageCandidates.Add(storageCand);
                }

                CollectHardware(hw, gpuCand, storageCand,
                    ref cpuName, ref cpuLoad, ref cpuTemp, ref cpuPower, ref cpuClock,
                    ref ramLoad, ref ramUsed, ref ramAvail,
                    tempSensors, fanControls, fanSpeeds, allReadings);

                // GPU AMD mà LHM không có cảm biến nhiệt (vd Radeon Pro VII) -> đọc thẳng ADL PMLog
                if (gpuCand != null && hw.HardwareType == HardwareType.GpuAmd &&
                    gpuCand.Temp <= 0 && gpuCand.HotspotTemp <= 0)
                {
                    int adlIdx = AdlPmLog.ParseIndex(hw.Identifier.ToString());
                    var m = adlIdx >= 0 ? AdlPmLog.TryRead(adlIdx) : null;
                    if (m != null)
                    {
                        if (m.Edge is float e)
                        {
                            gpuCand.Temp = e;
                            tempSensors.Add(MakeTemp($"/adl/{adlIdx}/temperature/edge", "GPU Core (ADL)", hw.Name, hw.HardwareType.ToString(), "GPU", e));
                        }
                        if (m.Hotspot is float h)
                        {
                            gpuCand.HotspotTemp = h;
                            tempSensors.Add(MakeTemp($"/adl/{adlIdx}/temperature/hotspot", "GPU Hot Spot (ADL)", hw.Name, hw.HardwareType.ToString(), "GPU", h));
                        }
                        if (m.Mem is float mm)
                        {
                            gpuCand.MemTemp = mm;
                            tempSensors.Add(MakeTemp($"/adl/{adlIdx}/temperature/mem", "GPU Memory (ADL)", hw.Name, hw.HardwareType.ToString(), "GPU", mm));
                        }
                        if (gpuCand.Power <= 0 && m.AsicPower is float p)
                            gpuCand.Power = p;
                    }
                }
            }

            if (_config.Storage)
                MergeWindowsStorage(storageCandidates, tempSensors);

            if (_config.Gpu && gpuCandidates.Count == 0)
            {
                try
                {
                    using var searcher = new ManagementObjectSearcher("SELECT Name, AdapterRAM FROM Win32_VideoController");
                    int idx = 0;
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        string vName = obj["Name"]?.ToString() ?? "";
                        if (string.IsNullOrWhiteSpace(vName) || vName.Contains("Basic Display", StringComparison.OrdinalIgnoreCase))
                            continue;
                        long vramBytes = obj["AdapterRAM"] != null ? Convert.ToInt64(obj["AdapterRAM"]) : 0;
                        gpuCandidates.Add(new GpuCandidate
                        {
                            Id = $"/wmi/gpu/{idx++}",
                            Name = vName,
                            Priority = vName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? 1 : 2,
                            VramTotalMB = vramBytes > 0 ? vramBytes / (1024f * 1024f) : 0
                        });
                    }
                }
                catch { }
            }

            if (_config.Storage && storageCandidates.Count == 0)
            {
                try
                {
                    using var searcher = new ManagementObjectSearcher("SELECT Model, InterfaceType, DeviceID FROM Win32_DiskDrive");
                    int idx = 0;
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        string iface = obj["InterfaceType"]?.ToString() ?? "";
                        if (_config.ExcludeUsbStorage && iface.Equals("USB", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string model = obj["Model"]?.ToString() ?? $"Drive {idx}";
                        storageCandidates.Add(new StorageCandidate
                        {
                            Id = $"/wmi/storage/{idx++}",
                            Name = model
                        });
                    }
                }
                catch { }
            }

            var bestGpu = (!string.IsNullOrEmpty(_config.PreferredGpuId)
                    ? gpuCandidates.FirstOrDefault(g => g.Id == _config.PreferredGpuId)
                    : null)
                ?? gpuCandidates
                    .OrderByDescending(g => (g.Temp > 0 || g.HotspotTemp > 0 || g.VramTotalMB > 512 || g.Power > 0) ? 10 : 0)
                    .ThenByDescending(g => g.Priority)
                    .ThenByDescending(g => g.Load > 0 ? g.Load : g.D3dLoad)
                    .FirstOrDefault();

            string gpuName = bestGpu?.Name ?? "GPU";
            float gpuLoad = bestGpu != null ? (bestGpu.Load > 0 ? bestGpu.Load : bestGpu.D3dLoad) : 0;
            float gpuTemp = bestGpu != null ? (bestGpu.Temp > 0 ? bestGpu.Temp : bestGpu.HotspotTemp) : 0;
            float gpuPower = bestGpu?.Power ?? 0;
            float gpuVramUsed = bestGpu?.VramUsedMB ?? 0;
            float gpuVramTotal = bestGpu?.VramTotalMB ?? 0;

            var bestDrive = (!string.IsNullOrEmpty(_config.PreferredStorageId)
                    ? storageCandidates.FirstOrDefault(d => d.Id == _config.PreferredStorageId)
                    : null)
                ?? storageCandidates
                    .OrderByDescending(d => d.Temp)
                    .FirstOrDefault();

            float diskTemp = bestDrive?.Temp ?? (storageCandidates.Count > 0 ? storageCandidates.Max(d => d.Temp) : 0);
            double diskActive = storageCandidates.Count > 0 ? storageCandidates.Max(d => d.Load) : 0;
            double diskReadMBs = storageCandidates.Sum(d => d.ReadMBs);
            double diskWriteMBs = storageCandidates.Sum(d => d.WriteMBs);

            if (bestDrive != null && !string.IsNullOrEmpty(_config.PreferredStorageId))
            {
                diskActive = bestDrive.Load;
                diskReadMBs = bestDrive.ReadMBs;
                diskWriteMBs = bestDrive.WriteMBs;
            }

            try
            {
                if (_diskTimeCounter != null)
                {
                    double pcActive = Math.Clamp(_diskTimeCounter.NextValue(), 0, 100);
                    if (diskActive <= 0 && pcActive > 0) diskActive = pcActive;
                }
                if (_diskReadCounter != null)
                {
                    double pcRead = Math.Max(0, _diskReadCounter.NextValue() / (1024.0 * 1024.0));
                    if (diskReadMBs <= 0 && pcRead > 0) diskReadMBs = pcRead;
                }
                if (_diskWriteCounter != null)
                {
                    double pcWrite = Math.Max(0, _diskWriteCounter.NextValue() / (1024.0 * 1024.0));
                    if (diskWriteMBs <= 0 && pcWrite > 0) diskWriteMBs = pcWrite;
                }
            }
            catch { }

            var dt = Math.Max(0.1, (now - _lastNetTime).TotalSeconds);
            var (rx, tx) = GetTotalNetworkBytes();
            double netDownMBs = Math.Max(0, (rx - _lastBytesReceived) / dt / (1024.0 * 1024.0));
            double netUpMBs = Math.Max(0, (tx - _lastBytesSent) / dt / (1024.0 * 1024.0));
            _lastBytesReceived = rx;
            _lastBytesSent = tx;
            _lastNetTime = now;

            var pawn = PawnIoHelper.GetStatus();

            return new
            {
                timestamp = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
                isAdmin = IsRunningAsAdmin(),
                sensorConfig = _config,
                pawnIo = new
                {
                    installed = pawn.installed,
                    running = pawn.running,
                    version = pawn.version
                },
                cpu = new
                {
                    name = cpuName,
                    load = Math.Round(cpuLoad, 1),
                    temp = Math.Round(cpuTemp, 1),
                    power = Math.Round(cpuPower, 1),
                    clock = Math.Round(cpuClock / 1000.0, 2)
                },
                gpu = new
                {
                    id = bestGpu?.Id ?? "",
                    name = gpuName,
                    load = Math.Round(gpuLoad, 1),
                    temp = Math.Round(gpuTemp, 1),
                    power = Math.Round(gpuPower, 1),
                    vramUsed = Math.Round(gpuVramUsed / 1024.0, 1),
                    vramTotal = Math.Round(gpuVramTotal / 1024.0, 1),
                    devices = gpuCandidates.Select(g => new
                    {
                        id = g.Id,
                        name = g.Name,
                        temp = Math.Round(g.Temp > 0 ? g.Temp : g.HotspotTemp, 1),
                        hotspot = Math.Round(g.HotspotTemp, 1),
                        memTemp = Math.Round(g.MemTemp, 1),
                        load = Math.Round(g.Load > 0 ? g.Load : g.D3dLoad, 1),
                        power = Math.Round(g.Power, 1),
                        coreClock = Math.Round(g.CoreClock, 0),
                        memClock = Math.Round(g.MemClock, 0),
                        fanRpm = Math.Round(g.FanRpm, 0),
                        fanPct = Math.Round(g.FanPercent, 0),
                        vramUsed = Math.Round(g.VramUsedMB / 1024.0, 1),
                        vramTotal = Math.Round(g.VramTotalMB / 1024.0, 1)
                    })
                },
                ram = new
                {
                    load = Math.Round(ramLoad, 1),
                    usedGB = Math.Round(ramUsed, 1),
                    totalGB = Math.Round(ramUsed + ramAvail, 1)
                },
                net = new
                {
                    downMBs = Math.Round(netDownMBs, 2),
                    upMBs = Math.Round(netUpMBs, 2)
                },
                disk = new
                {
                    id = bestDrive?.Id ?? "",
                    name = bestDrive?.Name ?? "Storage",
                    active = Math.Round(diskActive, 1),
                    temp = Math.Round(diskTemp, 1),
                    readMBs = Math.Round(diskReadMBs, 1),
                    writeMBs = Math.Round(diskWriteMBs, 1),
                    drives = storageCandidates.Select(d => new
                    {
                        id = d.Id,
                        name = d.Name,
                        temp = Math.Round(d.Temp, 1),
                        load = Math.Round(d.Load, 1),
                        readMBs = Math.Round(d.ReadMBs, 1),
                        writeMBs = Math.Round(d.WriteMBs, 1),
                        usedSpace = Math.Round(d.UsedSpace, 1)
                    })
                },
                tempSensors,
                fanControls,
                fanSpeeds,
                allReadingsCount = allReadings.Count
            };
        }
    }

    private static object MakeTemp(string id, string sensorName, string hwName, string hwType, string group, float val) => new
    {
        id,
        name = $"{Math.Round(val, 1)} °C - {sensorName} - {hwName}",
        label = $"{sensorName} - {hwName}",
        hardware = hwName,
        hardwareType = hwType,
        group,
        value = Math.Round(val, 1)
    };

    private volatile List<WmiDisk> _wmiDisks = new();
    private int _wmiBusy;

    private void RefreshWmiDisksAsync()
    {
        if (Interlocked.Exchange(ref _wmiBusy, 1) == 1) return;
        Task.Run(() =>
        {
            try { _wmiDisks = WindowsStorageInfo.Read(); }
            catch { }
            finally { Volatile.Write(ref _wmiBusy, 0); }
        });
    }

    private static bool NameMatches(string a, string b)
    {
        a = a.Trim().ToLowerInvariant();
        b = b.Trim().ToLowerInvariant();
        return a.Length > 0 && b.Length > 0 && (a == b || a.Contains(b) || b.Contains(a));
    }

    /// <summary>Bổ sung ổ mà LHM không thấy / không có nhiệt độ, bằng dữ liệu Windows Storage (WMI).</summary>
    private void MergeWindowsStorage(List<StorageCandidate> cands, List<object> tempSensors)
    {
        var unmatched = cands.ToList();
        foreach (var d in _wmiDisks)
        {
            bool usb = d.Bus == "USB";
            if (usb && _config.ExcludeUsbStorage) continue;

            var match = unmatched.FirstOrDefault(c => NameMatches(c.Name, d.Name));
            if (match != null)
            {
                unmatched.Remove(match);
                if (match.Temp <= 0 && d.Temp is float t)
                {
                    match.Temp = t;
                    tempSensors.Add(MakeTemp($"{match.Id}/temperature/wmi", "Temperature (Windows)", match.Name, "Storage", "Storage (HDD / SSD)", t));
                }
            }
            else
            {
                var c = new StorageCandidate
                {
                    Id = $"/wmi/storage/{d.DeviceId}",
                    Name = d.Name,
                    Temp = d.Temp ?? 0,
                    IsUsb = usb
                };
                cands.Add(c);
                if (d.Temp is float t2)
                    tempSensors.Add(MakeTemp($"{c.Id}/temperature", "Temperature (Windows)", d.Name, "Storage", "Storage (HDD / SSD)", t2));
            }
        }
    }

    // So sánh theo tên để không phụ thuộc enum SensorType.SmallData (có thể đổi/xóa giữa các bản LibreHardwareMonitor)
    private static bool IsDataSensor(SensorType t)
    {
        string n = t.ToString();
        return n == "Data" || n == "SmallData";
    }

    private static bool IsRunningAsAdmin()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public void SetFanPwm(string controlId, float percent)
    {
        lock (_lock)
        {
            if (_fanControls.TryGetValue(controlId, out var ctrl))
            {
                ctrl.SetSoftware(Math.Clamp(percent, 0f, 100f));
            }
        }
    }

    public void ResetFanDefault(string controlId)
    {
        lock (_lock)
        {
            if (_fanControls.TryGetValue(controlId, out var ctrl))
            {
                try { ctrl.SetDefault(); } catch { }
            }
        }
    }

    private static void UpdateHardwareRecursive(IHardware hw)
    {
        try { hw.Update(); } catch { }
        foreach (var sub in hw.SubHardware)
            UpdateHardwareRecursive(sub);
    }

    private void CollectHardware(IHardware hw, GpuCandidate? gpuCand, StorageCandidate? storageCand,
        ref string cpuName, ref float cpuLoad, ref float cpuTemp, ref float cpuPower, ref float cpuClock,
        ref float ramLoad, ref float ramUsed, ref float ramAvail,
        List<object> tempSensors, List<object> fanControls, List<object> fanSpeeds,
        List<HardwareReading> allReadings)
    {
        if (hw.HardwareType == HardwareType.Cpu) cpuName = hw.Name;

        foreach (var s in hw.Sensors)
        {
            if (!s.Value.HasValue || float.IsNaN(s.Value.Value) || float.IsInfinity(s.Value.Value))
                continue;

            float val = s.Value.Value;
            string sensorId = s.Identifier.ToString();

            allReadings.Add(new HardwareReading(
                HardwareName: hw.Name,
                HardwareType: hw.HardwareType.ToString(),
                SensorName: s.Name,
                SensorType: s.SensorType.ToString(),
                Identifier: sensorId,
                Value: val,
                Min: s.Min,
                Max: s.Max
            ));

            if (s.SensorType == SensorType.Temperature && val > -20 && val < 150)
            {
                string group = hw.HardwareType switch
                {
                    HardwareType.Storage => "Storage (HDD / SSD)",
                    HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => "GPU",
                    HardwareType.Cpu => "CPU",
                    _ => "Motherboard / Other"
                };

                tempSensors.Add(new
                {
                    id = sensorId,
                    name = $"{Math.Round(val, 1)} °C - {s.Name} - {hw.Name}",
                    label = $"{s.Name} - {hw.Name}",
                    hardware = hw.Name,
                    hardwareType = hw.HardwareType.ToString(),
                    group,
                    value = Math.Round(val, 1)
                });
            }

            if (hw.HardwareType == HardwareType.Cpu)
            {
                if (s.SensorType == SensorType.Load && s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))
                    cpuLoad = val;
                if (s.SensorType == SensorType.Temperature &&
                    (s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                     s.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                     s.Name.Contains("Core Max", StringComparison.OrdinalIgnoreCase) ||
                     cpuTemp == 0))
                    cpuTemp = val;
                if (s.SensorType == SensorType.Power &&
                    (s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) || cpuPower == 0))
                    cpuPower = val;
                if (s.SensorType == SensorType.Clock && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                    cpuClock = Math.Max(cpuClock, val);
            }
            else if (gpuCand != null)
            {
                if (s.SensorType == SensorType.Load)
                {
                    if (s.Name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                        gpuCand.Load = val;
                    else if (s.Name.Contains("D3D 3D", StringComparison.OrdinalIgnoreCase) ||
                             s.Name.Contains("Utilization", StringComparison.OrdinalIgnoreCase))
                        gpuCand.D3dLoad = Math.Max(gpuCand.D3dLoad, val);
                }
                else if (s.SensorType == SensorType.Temperature && val > 0 && val < 140)
                {
                    if (s.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("Hotspot", StringComparison.OrdinalIgnoreCase))
                    {
                        gpuCand.HotspotTemp = Math.Max(gpuCand.HotspotTemp, val);
                    }
                    else if (s.Name.Contains("Mem", StringComparison.OrdinalIgnoreCase))
                    {
                        gpuCand.MemTemp = Math.Max(gpuCand.MemTemp, val);
                    }
                    else if (s.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase) ||
                             s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                             s.Name.Contains("Edge", StringComparison.OrdinalIgnoreCase) ||
                             gpuCand.Temp == 0)
                    {
                        gpuCand.Temp = val;
                    }
                }
                else if (s.SensorType == SensorType.Power)
                {
                    gpuCand.Power = Math.Max(gpuCand.Power, val);
                }
                else if (s.SensorType == SensorType.Clock)
                {
                    if (s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase))
                        gpuCand.MemClock = Math.Max(gpuCand.MemClock, val);
                    else
                        gpuCand.CoreClock = Math.Max(gpuCand.CoreClock, val);
                }
                else if (s.SensorType == SensorType.Fan)
                {
                    gpuCand.FanRpm = Math.Max(gpuCand.FanRpm, val);
                }
                else if (s.SensorType == SensorType.Control)
                {
                    gpuCand.FanPercent = Math.Max(gpuCand.FanPercent, val);
                }
                else if (IsDataSensor(s.SensorType))
                {
                    float mb = s.SensorType.ToString() == "Data" ? val * 1024f : val;
                    if (s.Name.Contains("Memory Used", StringComparison.OrdinalIgnoreCase) &&
                        !s.Name.Contains("Shared", StringComparison.OrdinalIgnoreCase))
                        gpuCand.VramUsedMB = Math.Max(gpuCand.VramUsedMB, mb);
                    else if (s.Name.Contains("Memory Total", StringComparison.OrdinalIgnoreCase) &&
                             !s.Name.Contains("Shared", StringComparison.OrdinalIgnoreCase))
                        gpuCand.VramTotalMB = Math.Max(gpuCand.VramTotalMB, mb);
                }
            }
            else if (hw.HardwareType == HardwareType.Memory)
            {
                if (s.SensorType == SensorType.Load && s.Name.Equals("Memory", StringComparison.OrdinalIgnoreCase))
                    ramLoad = val;
                if (s.SensorType == SensorType.Data && s.Name.Equals("Memory Used", StringComparison.OrdinalIgnoreCase))
                    ramUsed = val;
                if (s.SensorType == SensorType.Data && s.Name.Equals("Memory Available", StringComparison.OrdinalIgnoreCase))
                    ramAvail = val;
            }
            else if (storageCand != null)
            {
                if (s.SensorType == SensorType.Temperature && val > 0 && val < 120)
                {
                    if (s.Name.Equals("Temperature", StringComparison.OrdinalIgnoreCase) || storageCand.Temp == 0)
                        storageCand.Temp = val;
                }
                else if (s.SensorType == SensorType.Load)
                {
                    if (s.Name.Contains("Total Activity", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("Read Activity", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("Write Activity", StringComparison.OrdinalIgnoreCase))
                    {
                        storageCand.Load = Math.Max(storageCand.Load, val);
                    }
                    else if (s.Name.Contains("Used Space", StringComparison.OrdinalIgnoreCase))
                    {
                        storageCand.UsedSpace = val;
                    }
                }
                else if (s.SensorType == SensorType.Throughput)
                {
                    float mbPerSec = val / (1024f * 1024f);
                    if (s.Name.Contains("Read", StringComparison.OrdinalIgnoreCase))
                        storageCand.ReadMBs += mbPerSec;
                    else if (s.Name.Contains("Write", StringComparison.OrdinalIgnoreCase))
                        storageCand.WriteMBs += mbPerSec;
                }
            }

            if (s.SensorType == SensorType.Control && s.Control != null)
            {
                _fanControls[sensorId] = s.Control;
                fanControls.Add(new
                {
                    id = sensorId,
                    index = s.Index,
                    name = $"{s.Name} - {hw.Name}",
                    hardware = hw.Name,
                    pwm = Math.Round(val, 1)
                });
            }
            else if (s.SensorType == SensorType.Fan)
            {
                fanSpeeds.Add(new
                {
                    id = sensorId,
                    index = s.Index,
                    name = $"{s.Name} - {hw.Name}",
                    hardware = hw.Name,
                    rpm = Math.Round(val, 0)
                });
            }
        }

        foreach (var sub in hw.SubHardware)
            CollectHardware(sub, gpuCand, storageCand,
                ref cpuName, ref cpuLoad, ref cpuTemp, ref cpuPower, ref cpuClock,
                ref ramLoad, ref ramUsed, ref ramAvail,
                tempSensors, fanControls, fanSpeeds, allReadings);
    }

    private static (long rx, long tx) GetTotalNetworkBytes()
    {
        long rx = 0, tx = 0;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var stats = nic.GetIPStatistics();
            rx += stats.BytesReceived;
            tx += stats.BytesSent;
        }
        return (rx, tx);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var ctrl in _fanControls.Values)
            {
                try { ctrl.SetDefault(); } catch { }
            }
            _computer.Close();
        }
        _diskTimeCounter?.Dispose();
        _diskReadCounter?.Dispose();
        _diskWriteCounter?.Dispose();
    }
}
