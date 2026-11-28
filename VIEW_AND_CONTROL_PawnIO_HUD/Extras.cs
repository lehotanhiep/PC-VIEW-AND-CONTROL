using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace CleanFanControl;

/// <summary>Một ổ đĩa vật lý theo Windows Storage Management (không cần driver).</summary>
public static class Diag
{
    private static readonly object _l = new();
    private static string Path_ => System.IO.Path.Combine(AppContext.BaseDirectory, "app.log");

    public static void Log(string msg)
    {
        try { lock (_l) File.AppendAllText(Path_, $"{DateTime.Now:HH:mm:ss.fff}  {msg}{Environment.NewLine}"); } catch { }
    }

    public static void Fatal(string where, Exception? ex)
    {
        Log($"FATAL [{where}] {ex}");
        try { MessageBox.Show($"CleanFanControl gặp lỗi ({where}):\n\n{ex?.Message}\n\nChi tiết đã ghi vào app.log cạnh file exe.", "CleanFanControl", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
    }
}

public sealed record WmiDisk(string DeviceId, string Name, string Media, string Bus, float? Temp, string Health);

public static class WindowsStorageInfo
{
    private static string MediaName(object? v) => Convert.ToInt32(v ?? 0) switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "Unspecified" };

    private static string BusName(object? v) => Convert.ToInt32(v ?? 0) switch
    {
        3 => "ATA", 7 => "USB", 8 => "RAID", 10 => "SAS", 11 => "SATA", 17 => "NVMe", var x => "Bus" + x
    };

    public static List<WmiDisk> Read()
    {
        var result = new List<WmiDisk>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();

            var temps = new Dictionary<string, float>();
            using (var s = new ManagementObjectSearcher(scope,
                new ObjectQuery("SELECT DeviceId, Temperature FROM MSFT_StorageReliabilityCounter")))
            {
                foreach (ManagementObject o in s.Get())
                {
                    string? id = o["DeviceId"]?.ToString();
                    if (id == null || o["Temperature"] == null) continue;
                    float t = Convert.ToSingle(o["Temperature"]);
                    if (t > 0 && t < 120) temps[id] = t;
                }
            }

            using (var s = new ManagementObjectSearcher(scope,
                new ObjectQuery("SELECT DeviceId, FriendlyName, MediaType, BusType, HealthStatus FROM MSFT_PhysicalDisk")))
            {
                foreach (ManagementObject o in s.Get())
                {
                    string id = o["DeviceId"]?.ToString() ?? "";
                    result.Add(new WmiDisk(
                        id,
                        (o["FriendlyName"]?.ToString() ?? "Disk " + id).Trim(),
                        MediaName(o["MediaType"]),
                        BusName(o["BusType"]),
                        temps.TryGetValue(id, out var tv) ? tv : null,
                        o["HealthStatus"]?.ToString() ?? ""));
                }
            }
        }
        catch { }
        return result;
    }

    /// <summary>Liệt kê Win32_DiskDrive (dùng cho file chẩn đoán).</summary>
    public static string DescribeDiskDrives()
    {
        var sb = new StringBuilder();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Index, Model, InterfaceType, Size, PNPDeviceID FROM Win32_DiskDrive");
            foreach (ManagementObject o in s.Get())
                sb.AppendLine($"Win32_DiskDrive #{o["Index"]}: {o["Model"]} | {o["InterfaceType"]} | {o["Size"]} bytes | {o["PNPDeviceID"]}");
        }
        catch (Exception ex) { sb.AppendLine("Win32_DiskDrive lỗi: " + ex.Message); }
        return sb.ToString();
    }
}

public sealed class AdlMetrics
{
    public float? Edge, Mem, Hotspot, AsicPower;
}

/// <summary>
/// Đọc nhiệt độ GPU AMD trực tiếp qua ADL PMLog khi LibreHardwareMonitor không expose cảm biến
/// (ví dụ Radeon Pro VII: Overdrive "not supported" nhưng PMLog vẫn có dữ liệu).
/// Chỉ số cảm biến theo thứ tự enum ADL_PMLOG_SENSORS (xem mục "ADL PMLog raw" trong hardware_dump.txt để đối chiếu).
/// </summary>
internal static class AdlPmLog
{
    private const int IdxTempEdge = 8, IdxTempMem = 9, IdxAsicPower = 23, IdxTempHotspot = 27;
    private const int MaxSensors = 256;
    private const int BufferBytes = 4 + 8 * 512; // dư chỗ cho an toàn

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AllocDelegate(int size);
    private static readonly AllocDelegate _alloc = size => Marshal.AllocHGlobal(size);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Main_Control_Create(AllocDelegate cb, int enumConnectedAdapters, out IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, IntPtr output);

    private static IntPtr _ctx;
    private static bool _failed;
    private static bool _guardChecked, _guardActive;
    private static string GuardPath => Path.Combine(AppContext.BaseDirectory, "adl.guard");

    private static void ClearGuard()
    {
        if (!_guardActive) return;
        _guardActive = false;
        try { File.Delete(GuardPath); } catch { }
        Diag.Log("ADL: lần gọi đầu thành công");
    }

    public static int ParseIndex(string identifier)
    {
        int slash = identifier.LastIndexOf('/');
        return slash >= 0 && int.TryParse(identifier[(slash + 1)..], out int i) ? i : -1;
    }

    private static bool EnsureContext()
    {
        if (_failed) return false;
        if (_ctx != IntPtr.Zero) return true;
        if (!_guardChecked)
        {
            _guardChecked = true;
            if (File.Exists(GuardPath))
            {
                _failed = true;
                Diag.Log("ADL bị tắt: lần chạy trước crash trong ADL (xóa file adl.guard để thử lại)");
                return false;
            }
            try { File.WriteAllText(GuardPath, DateTime.Now.ToString()); _guardActive = true; } catch { }
            Diag.Log("ADL: bắt đầu gọi lần đầu");
        }
        try
        {
            if (ADL2_Main_Control_Create(_alloc, 1, out _ctx) != 0 || _ctx == IntPtr.Zero) { _failed = true; return false; }
            return true;
        }
        catch { _failed = true; return false; }
    }

    private static bool Query(int adapterIndex, IntPtr buf)
    {
        foreach (int size in new[] { 4 + 8 * MaxSensors, 0 })
        {
            for (int i = 0; i < BufferBytes; i += 4) Marshal.WriteInt32(buf, i, 0);
            Marshal.WriteInt32(buf, 0, size);
            if (ADL2_New_QueryPMLogData_Get(_ctx, adapterIndex, buf) == 0) return true;
        }
        return false;
    }

    private static float? Sensor(IntPtr buf, int idx, float min, float max)
    {
        int off = 4 + idx * 8;
        if (Marshal.ReadInt32(buf, off) == 0) return null;
        float v = Marshal.ReadInt32(buf, off + 4);
        return v > min && v < max ? v : null;
    }

    public static AdlMetrics? TryRead(int adapterIndex)
    {
        if (!EnsureContext()) return null;
        IntPtr buf = Marshal.AllocHGlobal(BufferBytes);
        try
        {
            if (!Query(adapterIndex, buf)) return null;
            var m = new AdlMetrics
            {
                Edge = Sensor(buf, IdxTempEdge, 0, 150),
                Mem = Sensor(buf, IdxTempMem, 0, 150),
                Hotspot = Sensor(buf, IdxTempHotspot, 0, 150),
                AsicPower = Sensor(buf, IdxAsicPower, -1, 1000)
            };
            return m.Edge == null && m.Mem == null && m.Hotspot == null ? null : m;
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buf); ClearGuard(); }
    }

    /// <summary>Danh sách "chỉ số:giá trị" của mọi cảm biến ADL báo supported (cho file chẩn đoán).</summary>
    public static string DumpRaw(int adapterIndex)
    {
        if (!EnsureContext()) return "(ADL không khả dụng)";
        IntPtr buf = Marshal.AllocHGlobal(BufferBytes);
        try
        {
            if (!Query(adapterIndex, buf)) return "(QueryPMLogData lỗi)";
            var sb = new StringBuilder();
            for (int i = 0; i < MaxSensors; i++)
            {
                int off = 4 + i * 8;
                if (Marshal.ReadInt32(buf, off) != 0) sb.Append($"[{i}]={Marshal.ReadInt32(buf, off + 4)}  ");
            }
            return sb.ToString();
        }
        catch (Exception ex) { return "lỗi: " + ex.Message; }
        finally { Marshal.FreeHGlobal(buf); ClearGuard(); }
    }
}


/// <summary>Quản lý lưu trạng thái toàn cục (vị trí HUD, cửa sổ chính, curves, gán quạt, khởi động cùng Windows).</summary>
public sealed class FanAssignmentState
{
    [System.Text.Json.Serialization.JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("curveId")]
    public string CurveId { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("rpmId")]
    public string RpmId { get; set; } = "";
}

public sealed class CurvePointState
{
    public float Temp { get; set; }
    public float Pwm { get; set; }
}

public sealed class CurveState
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("sourceMatch")]
    public string SourceMatch { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("sourceId")]
    public string SourceId { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("pts")]
    public List<List<float>> Pts { get; set; } = new();
}

public sealed class AppStateData
{
    [System.Text.Json.Serialization.JsonPropertyName("hudX")]
    public int? HudX { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("hudY")]
    public int? HudY { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("hudWidth")]
    public int? HudWidth { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("hudVisible")]
    public bool HudVisible { get; set; } = true;

    [System.Text.Json.Serialization.JsonPropertyName("hudTopMost")]
    public bool HudTopMost { get; set; } = true;

    [System.Text.Json.Serialization.JsonPropertyName("mainWindowVisible")]
    public bool MainWindowVisible { get; set; } = true;

    [System.Text.Json.Serialization.JsonPropertyName("mainWindowX")]
    public int MainWindowX { get; set; } = -1;

    [System.Text.Json.Serialization.JsonPropertyName("mainWindowY")]
    public int MainWindowY { get; set; } = -1;

    [System.Text.Json.Serialization.JsonPropertyName("mainWindowWidth")]
    public int MainWindowWidth { get; set; } = 1440;

    [System.Text.Json.Serialization.JsonPropertyName("mainWindowHeight")]
    public int MainWindowHeight { get; set; } = 880;

    [System.Text.Json.Serialization.JsonPropertyName("autoStartEnabled")]
    public bool AutoStartEnabled { get; set; } = false;

    [System.Text.Json.Serialization.JsonPropertyName("language")]
    public string Language { get; set; } = "en";

    [System.Text.Json.Serialization.JsonPropertyName("fanAssignments")]
    public Dictionary<string, FanAssignmentState> FanAssignments { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("curves")]
    public List<CurveState>? Curves { get; set; }
}

public static class AppConfigPaths
{
    public static string DataDir
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
            {
                string dir = Path.Combine(local, "VIEW & CONTROL");
                string legacyDir = Path.Combine(local, "CleanFanControl");
                try
                {
                    Directory.CreateDirectory(dir);
                    if (Directory.Exists(legacyDir))
                    {
                        foreach (string fileName in new[] { "app_state.json", "sensor_settings.json" })
                        {
                            string src = Path.Combine(legacyDir, fileName);
                            string dst = Path.Combine(dir, fileName);
                            if (File.Exists(src) && !File.Exists(dst))
                            {
                                try { File.Copy(src, dst, false); } catch { }
                            }
                        }
                    }
                    return dir;
                }
                catch { }
            }
            return AppContext.BaseDirectory;
        }
    }

    public static string StatePath => Path.Combine(DataDir, "app_state.json");
    public static string LegacyStatePath => Path.Combine(AppContext.BaseDirectory, "app_state.json");
    public static string SensorSettingsPath => Path.Combine(DataDir, "sensor_settings.json");
    public static string LegacySensorSettingsPath => Path.Combine(AppContext.BaseDirectory, "sensor_settings.json");
}

public static class AppStateStore
{
    private static readonly object _lock = new();
    private static AppStateData? _cached;

    private static AppStateData? TryReadJson(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return System.Text.Json.JsonSerializer.Deserialize<AppStateData>(json,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex)
        {
            Diag.Log($"AppStateStore đọc {path} lỗi: " + ex.Message);
            return null;
        }
    }

    public static AppStateData Load()
    {
        lock (_lock)
        {
            if (_cached != null) return _cached;

            var primary = TryReadJson(AppConfigPaths.StatePath);
            var legacy = TryReadJson(AppConfigPaths.LegacyStatePath);

            if (primary != null && legacy != null)
            {
                var pTime = File.GetLastWriteTimeUtc(AppConfigPaths.StatePath);
                var lTime = File.GetLastWriteTimeUtc(AppConfigPaths.LegacyStatePath);
                _cached = lTime > pTime ? legacy : primary;
            }
            else
            {
                _cached = primary ?? legacy ?? new AppStateData();
            }

            if (primary == null && legacy != null)
            {
                SaveInternal(_cached);
            }
            return _cached;
        }
    }

    public static void Update(Action<AppStateData> mutate)
    {
        lock (_lock)
        {
            var data = Load();
            mutate(data);
            SaveInternal(data);
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions _jsonWriteOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    };

    private static void SaveInternal(AppStateData data)
    {
        try
        {
            string json = System.Text.Json.JsonSerializer.Serialize(data, _jsonWriteOpts);
            string target = AppConfigPaths.StatePath;
            string tmp = target + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, target, overwrite: true);

            try
            {
                string legacyTmp = AppConfigPaths.LegacyStatePath + ".tmp";
                File.WriteAllText(legacyTmp, json);
                File.Move(legacyTmp, AppConfigPaths.LegacyStatePath, overwrite: true);
            }
            catch { }
        }
        catch (Exception ex)
        {
            Diag.Log("AppStateStore.Save lỗi: " + ex.Message);
        }
    }
}

public static class WindowsStartupManager
{
    private const string TaskName = "VIEW_AND_CONTROL_AutoStart";
    private const string LegacyTaskName = "CleanFanControl_AutoStart";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupLnkName = "VIEW & CONTROL.lnk";
    private const string LegacyStartupLnkName = "CleanFanControl.lnk";

    public static string GetStartupFolder()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.Startup);
    }

    private static string GetStartupLnkPath()
    {
        return Path.Combine(GetStartupFolder(), StartupLnkName);
    }

    private static string GetCurrentUserId()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (!string.IsNullOrWhiteSpace(id.Name))
                return id.Name;
        }
        catch { }
        return Environment.UserDomainName + "\\" + Environment.UserName;
    }

    private static void DeleteScheduledTask(string name)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Delete /TN \"{name}\" /F",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(2500);
        }
        catch { }
    }

    private static bool QueryScheduledTaskExists(string name)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{name}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p != null)
            {
                p.WaitForExit(2500);
                return p.ExitCode == 0;
            }
        }
        catch { }
        return false;
    }

    private static void CleanLegacyEntries(string startupDir)
    {
        try
        {
            using var rk = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            rk?.DeleteValue("CleanFanControl", false);
            rk?.DeleteValue("VIEW & CONTROL", false);
        }
        catch { }

        DeleteScheduledTask(LegacyTaskName);

        try
        {
            string oldLnk = Path.Combine(startupDir, LegacyStartupLnkName);
            if (File.Exists(oldLnk)) File.Delete(oldLnk);
        }
        catch { }

        try
        {
            string oldWww = Path.Combine(startupDir, "wwwroot");
            if (Directory.Exists(oldWww)) Directory.Delete(oldWww, true);
        }
        catch { }

        foreach (string pattern in new[] { "CleanFanControl.*", "VIEW & CONTROL.exe", "VIEW & CONTROL.dll", "VIEW & CONTROL.*.json", "app.ico", "LibreHardwareMonitorLib.*", "HidSharp.*", "System.Management.*", "System.CodeDom.*" })
        {
            try
            {
                foreach (string f in Directory.GetFiles(startupDir, pattern))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }
    }

    public static bool IsEnabled()
    {
        try
        {
            string startupDir = GetStartupFolder();
            if (string.IsNullOrWhiteSpace(startupDir)) return false;
            return File.Exists(GetStartupLnkPath()) && QueryScheduledTaskExists(TaskName);
        }
        catch
        {
            return false;
        }
    }

    private static void CreateElevatedTriggerShortcut(string lnkPath, string workingDir, string iconPath)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null)
            throw new InvalidOperationException("WScript.Shell COM object is unavailable.");

        dynamic? shell = Activator.CreateInstance(shellType);
        if (shell == null)
            throw new InvalidOperationException("Failed to create WScript.Shell instance.");

        try
        {
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            try
            {
                string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
                shortcut.TargetPath = Path.Combine(sysDir, "schtasks.exe");
                shortcut.Arguments = $"/Run /TN \"{TaskName}\"";
                shortcut.WorkingDirectory = workingDir;
                shortcut.WindowStyle = 7;
                shortcut.Description = "VIEW & CONTROL — Live Hardware Monitor & Fan Control (Admin AutoStart)";
                if (File.Exists(iconPath))
                    shortcut.IconLocation = iconPath + ",0";
                shortcut.Save();
            }
            finally
            {
                if (Marshal.IsComObject(shortcut))
                    Marshal.FinalReleaseComObject(shortcut);
            }
        }
        finally
        {
            if (Marshal.IsComObject(shell))
                Marshal.FinalReleaseComObject(shell);
        }
    }

    private static (bool ok, string err) RegisterElevatedTask(string exePath, string workDir)
    {
        string userId = GetCurrentUserId();
        string xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.3"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>VIEW &amp; CONTROL AutoStart with Administrator Privileges</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{System.Security.SecurityElement.Escape(userId)}</UserId>
      <Delay>PT3S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{System.Security.SecurityElement.Escape(userId)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>false</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>5</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{System.Security.SecurityElement.Escape(exePath)}</Command>
      <WorkingDirectory>{System.Security.SecurityElement.Escape(workDir)}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

        string tempXml = Path.Combine(Path.GetTempPath(), "view_and_control_autostart.xml");
        File.WriteAllText(tempXml, xml, System.Text.Encoding.Unicode);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null)
                return (false, "Unable to launch schtasks.exe.");
            string stderr = p.StandardError.ReadToEnd();
            string stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            if (p.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
                return (false, $"schtasks exited with code {p.ExitCode}: {detail}");
            }
            return (true, "");
        }
        finally
        {
            try { File.Delete(tempXml); } catch { }
        }
    }

    public static (bool ok, string messageEn, string messageVi) SetEnabled(bool enable)
    {
        try
        {
            string startupDir = GetStartupFolder();
            if (string.IsNullOrWhiteSpace(startupDir))
            {
                return (false, "Could not locate the Windows Startup folder.", "Không tìm thấy thư mục Startup của Windows.");
            }

            Directory.CreateDirectory(startupDir);
            CleanLegacyEntries(startupDir);

            string lnkPath = GetStartupLnkPath();

            if (enable)
            {
                string currentExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "VIEW & CONTROL.exe");
                string workingDir = Path.GetDirectoryName(currentExe) ?? AppContext.BaseDirectory.TrimEnd('\\');
                string iconPath = Path.Combine(workingDir, "app.ico");
                if (!File.Exists(iconPath))
                    iconPath = currentExe;

                var taskRes = RegisterElevatedTask(currentExe, workingDir);
                if (!taskRes.ok)
                {
                    return (
                        false,
                        $"Failed to register elevated startup task (run app as Administrator): {taskRes.err}",
                        $"Không thể đăng ký tác vụ khởi động quyền Admin (hãy chạy app bằng quyền Administrator): {taskRes.err}"
                    );
                }

                CreateElevatedTriggerShortcut(lnkPath, workingDir, iconPath);

                Diag.Log($"AutoStart ON: created shortcut {lnkPath} + elevated task {TaskName} -> {currentExe}");
                return (
                    true,
                    $"Enabled Windows Startup with Administrator privileges (shortcut: {lnkPath}).",
                    $"Đã bật khởi động cùng Windows với quyền Administrator (shortcut: {lnkPath})."
                );
            }
            else
            {
                if (File.Exists(lnkPath))
                    File.Delete(lnkPath);
                DeleteScheduledTask(TaskName);

                Diag.Log("AutoStart OFF: removed shortcut and scheduled task");
                return (
                    true,
                    "Removed shortcut and disabled Windows Startup.",
                    "Đã xóa shortcut và tắt khởi động cùng Windows."
                );
            }
        }
        catch (Exception ex)
        {
            Diag.Log("AutoStart error: " + ex.Message);
            return (
                false,
                "Failed to update Windows Startup: " + ex.Message,
                "Lỗi khi cập nhật khởi động cùng Windows: " + ex.Message
            );
        }
    }
}
