using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CleanFanControl;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        Diag.Log("=== khởi động ===");
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Diag.Fatal("ThreadException", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Diag.Fatal("UnhandledException", e.ExceptionObject as Exception);
        try
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm());
        }
        catch (Exception ex)
        {
            Diag.Fatal("Main", ex);
        }
    }
}

public sealed class MainForm : Form
{
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private HardwareTelemetry? _telemetry;
    private readonly System.Windows.Forms.Timer _pollTimer = new() { Interval = 800 };
    private HudOverlayForm? _hudForm;
    private NotifyIcon? _trayIcon;
    private ToolStripMenuItem? _trayToggleMainItem;
    private ToolStripMenuItem? _trayToggleHudItem;
    private ToolStripMenuItem? _trayExitItem;
    private bool _mainReady;
    private bool _isPolling;
    private bool _allowRealExit;
    private bool _isInitializingWindow = true;

    private static Icon LoadAppIcon()
    {
        try
        {
            string icoFile = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoFile))
                return new Icon(icoFile);
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                var extracted = Icon.ExtractAssociatedIcon(exePath);
                if (extracted != null) return extracted;
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    public MainForm()
    {
        var saved = AppStateStore.Load();

        Text = "VIEW & CONTROL — Live Hardware Monitor & Fan Control";
        Width = Math.Clamp(saved.MainWindowWidth, 800, 3840);
        Height = Math.Clamp(saved.MainWindowHeight, 560, 2160);
        BackColor = Color.FromArgb(30, 30, 30);
        Icon = LoadAppIcon();

        if (saved.MainWindowX >= 0 && saved.MainWindowY >= 0)
        {
            var rect = new Rectangle(saved.MainWindowX, saved.MainWindowY, 300, 200);
            if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(rect)))
            {
                StartPosition = FormStartPosition.Manual;
                Location = new Point(saved.MainWindowX, saved.MainWindowY);
            }
            else
            {
                StartPosition = FormStartPosition.CenterScreen;
            }
        }
        else
        {
            StartPosition = FormStartPosition.CenterScreen;
        }

        // Nếu lần trước người dùng đã tắt/ẩn cửa sổ chính (chỉ để HUD góc màn hình) -> khởi động ẩn ngay
        if (!saved.MainWindowVisible)
        {
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
        }

        InitTrayIcon(saved.Language);

        Controls.Add(_webView);
        Load += async (_, _) => await InitAsync();

        Shown += (_, _) =>
        {
            if (!saved.MainWindowVisible)
            {
                Hide();
                ShowInTaskbar = true;
                WindowState = FormWindowState.Normal;
            }
            _isInitializingWindow = false;
            if (Visible && WindowState == FormWindowState.Normal)
                SaveMainBoundsIfVisible();
        };

        Move += (_, _) => SaveMainBoundsIfVisible();
        Resize += (_, _) =>
        {
            if (_isInitializingWindow) return;
            if (WindowState == FormWindowState.Minimized)
            {
                Hide();
                AppStateStore.Update(s => s.MainWindowVisible = false);
                return;
            }
            SaveMainBoundsIfVisible();
        };

        FormClosing += (_, e) =>
        {
            // Bấm nút X trên cửa sổ chính -> Ẩn cửa sổ (giữ HUD & quạt chạy nền) và lưu trạng thái ẩn
            if (!_allowRealExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                _hudForm?.SaveCurrentLocation();
                AppStateStore.Update(s => s.MainWindowVisible = false);
                return;
            }

            _pollTimer.Stop();
            _hudForm?.SaveCurrentLocation();
            _hudForm?.Close();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            _telemetry?.Dispose();
        };
    }

    private void SaveMainBoundsIfVisible()
    {
        if (_isInitializingWindow || !Visible || WindowState != FormWindowState.Normal) return;
        int x = Location.X, y = Location.Y, w = Width, h = Height;
        AppStateStore.Update(s =>
        {
            s.MainWindowX = x;
            s.MainWindowY = y;
            s.MainWindowWidth = w;
            s.MainWindowHeight = h;
            s.MainWindowVisible = true;
        });
    }

    private void InitTrayIcon(string lang)
    {
        var menu = new ContextMenuStrip();
        _trayToggleMainItem = new ToolStripMenuItem("", null, (_, _) => ToggleMainWindow());
        _trayToggleHudItem = new ToolStripMenuItem("", null, (_, _) => ToggleHudVisibility());
        _trayExitItem = new ToolStripMenuItem("", null, (_, _) => ExitApplication());

        menu.Items.Add(_trayToggleMainItem);
        menu.Items.Add(_trayToggleHudItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_trayExitItem);

        _trayIcon = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "VIEW & CONTROL",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ToggleMainWindow();
        UpdateTrayLanguage(lang);
    }

    private void UpdateTrayLanguage(string lang)
    {
        bool isVi = string.Equals(lang, "vi", StringComparison.OrdinalIgnoreCase);
        if (_trayToggleMainItem != null)
            _trayToggleMainItem.Text = isVi ? "Mở / Ẩn bảng điều khiển" : "Show / Hide Control Panel";
        if (_trayToggleHudItem != null)
            _trayToggleHudItem.Text = isVi ? "Bật / Tắt thanh HUD" : "Show / Hide Floating HUD";
        if (_trayExitItem != null)
            _trayExitItem.Text = isVi ? "Thoát hoàn toàn" : "Exit Application";
    }

    private void ToggleMainWindow()
    {
        if (Visible && WindowState != FormWindowState.Minimized)
        {
            Hide();
            _hudForm?.SaveCurrentLocation();
            AppStateStore.Update(s => s.MainWindowVisible = false);
        }
        else
        {
            ShowInTaskbar = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            SaveMainBoundsIfVisible();
        }
    }

    private void ToggleHudVisibility()
    {
        if (_hudForm == null) return;
        if (_hudForm.Visible)
        {
            _hudForm.SaveCurrentLocation();
            _hudForm.Hide();
            AppStateStore.Update(s => s.HudVisible = false);
        }
        else
        {
            _hudForm.Show();
            _hudForm.ApplyTopMostState();
            _hudForm.SaveCurrentLocation();
            AppStateStore.Update(s => s.HudVisible = true);
        }
    }

    private void ExitApplication()
    {
        _allowRealExit = true;
        _hudForm?.SaveCurrentLocation();
        if (Visible && WindowState == FormWindowState.Normal)
            SaveMainBoundsIfVisible();
        Close();
    }

    private async Task InitMainWebViewSafeAsync()
    {
        string userDataRoot = Path.Combine(AppConfigPaths.DataDir, "WebView2_Main");
        try { Directory.CreateDirectory(userDataRoot); } catch { }

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                if (IsDisposed) return;
                if (!IsHandleCreated) CreateControl();
                string profileDir = attempt == 1
                    ? userDataRoot
                    : Path.Combine(AppConfigPaths.DataDir, "WebView2_Main_" + Guid.NewGuid().ToString("N")[..8]);
                try { Directory.CreateDirectory(profileDir); } catch { }

                var env = await CoreWebView2Environment.CreateAsync(null, profileDir);
                if (IsDisposed) return;
                await _webView.EnsureCoreWebView2Async(env);
                Diag.Log($"InitAsync: WebView2 sẵn sàng (lần {attempt}, profile={profileDir})");
                return;
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                Diag.Log($"InitAsync: WebView2 COMException lần {attempt} (0x{ex.HResult:X8}): {ex.Message}");
                if (attempt == 2)
                {
                    Diag.Log("InitAsync: bỏ qua WebView2 chính sau 2 lần lỗi COM (0x80004004), vẫn chạy cảm biến & HUD");
                }
                else
                {
                    await Task.Delay(250);
                }
            }
            catch (Exception ex)
            {
                Diag.Log($"InitAsync: WebView2 lỗi lần {attempt}: {ex.Message}");
                if (attempt == 2) return;
                await Task.Delay(250);
            }
        }
    }

    private async Task InitAsync()
    {
        var saved = AppStateStore.Load();

        _hudForm = new HudOverlayForm(onToggleMainWindow: ToggleMainWindow);
        if (saved.HudVisible)
        {
            _hudForm.Show();
        }

        Diag.Log("InitAsync: HUD đã tạo, khởi tạo WebView2");
        if (!IsHandleCreated) CreateControl();
        await InitMainWebViewSafeAsync();
        if (_webView.CoreWebView2 == null)
        {
            Diag.Log("InitAsync: CoreWebView2 null, vẫn tiếp tục khởi tạo phần cứng & HUD");
        }
        else
        {
        _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "app.local",
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            CoreWebView2HostResourceAccessKind.Allow);

        if (_webView.CoreWebView2 != null)
        {
        _webView.CoreWebView2.WebMessageReceived += async (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                if (!doc.RootElement.TryGetProperty("type", out var typeProp)) return;
                string? msgType = typeProp.GetString();

                if (msgType == "setFanPwm")
                {
                    string id = doc.RootElement.GetProperty("id").GetString() ?? "";
                    float pwm = doc.RootElement.GetProperty("pwm").GetSingle();
                    _ = Task.Run(() => _telemetry?.SetFanPwm(id, pwm));
                }
                else if (msgType == "resetFanDefault")
                {
                    string id = doc.RootElement.GetProperty("id").GetString() ?? "";
                    _ = Task.Run(() => _telemetry?.ResetFanDefault(id));
                }
                else if (msgType == "saveSensorSettings")
                {
                    var cfgJson = doc.RootElement.GetProperty("config").GetRawText();
                    var cfg = JsonSerializer.Deserialize<SensorConfig>(cfgJson, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                    if (cfg != null)
                    {
                        await Task.Run(() => _telemetry?.ApplySensorConfig(cfg));
                    }
                }
                else if (msgType == "saveUiState")
                {
                    var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    bool hasAssignments = doc.RootElement.TryGetProperty("fanAssignments", out var faProp);
                    bool hasCurves = doc.RootElement.TryGetProperty("curves", out var cvProp);
                    bool hasHudTopMost = doc.RootElement.TryGetProperty("hudTopMost", out var tmProp);
                    bool hasHudVisible = doc.RootElement.TryGetProperty("hudVisible", out var hvProp);
                    bool hasLang = doc.RootElement.TryGetProperty("language", out var langProp);

                    Dictionary<string, FanAssignmentState>? assignments = null;
                    List<CurveState>? curves = null;
                    bool hudTopMostVal = true;
                    bool hudVisibleVal = true;
                    string langVal = "en";

                    if (hasAssignments)
                        assignments = JsonSerializer.Deserialize<Dictionary<string, FanAssignmentState>>(faProp.GetRawText(), jsonOpts);
                    if (hasCurves)
                        curves = JsonSerializer.Deserialize<List<CurveState>>(cvProp.GetRawText(), jsonOpts);
                    if (hasHudTopMost)
                        hudTopMostVal = tmProp.GetBoolean();
                    if (hasHudVisible)
                        hudVisibleVal = hvProp.GetBoolean();
                    if (hasLang)
                        langVal = string.Equals(langProp.GetString(), "vi", StringComparison.OrdinalIgnoreCase) ? "vi" : "en";

                    AppStateStore.Update(s =>
                    {
                        if (hasAssignments && assignments != null) s.FanAssignments = assignments;
                        if (hasCurves && curves != null) s.Curves = curves;
                        if (hasHudTopMost) s.HudTopMost = hudTopMostVal;
                        if (hasHudVisible) s.HudVisible = hudVisibleVal;
                        if (hasLang) s.Language = langVal;
                    });
                    if (hasLang)
                    {
                        UpdateTrayLanguage(langVal);
                        _hudForm?.SetLanguage(langVal);
                    }
                }
                else if (msgType == "toggleHud")
                {
                    ToggleHudVisibility();
                }
                else if (msgType == "setHudTopMost" && _hudForm != null)
                {
                    bool val = doc.RootElement.GetProperty("value").GetBoolean();
                    _hudForm.AlwaysOnTop = val;
                    AppStateStore.Update(s => s.HudTopMost = val);
                }
                else if (msgType == "setLanguage")
                {
                    string reqLang = doc.RootElement.TryGetProperty("lang", out var lp) ? (lp.GetString() ?? "en") : "en";
                    string normalized = string.Equals(reqLang, "vi", StringComparison.OrdinalIgnoreCase) ? "vi" : "en";
                    AppStateStore.Update(s => s.Language = normalized);
                    UpdateTrayLanguage(normalized);
                    _hudForm?.SetLanguage(normalized);
                }
                else if (msgType == "setAutoStart")
                {
                    bool enable = doc.RootElement.GetProperty("value").GetBoolean();
                    var res = await Task.Run(() => WindowsStartupManager.SetEnabled(enable));
                    bool current = await Task.Run(() => WindowsStartupManager.IsEnabled());
                    AppStateStore.Update(s => s.AutoStartEnabled = current);
                    string lang = AppStateStore.Load().Language;
                    string msgText = string.Equals(lang, "vi", StringComparison.OrdinalIgnoreCase) ? res.messageVi : res.messageEn;
                    string reply = JsonSerializer.Serialize(new
                    {
                        type = "autoStartResult",
                        ok = res.ok,
                        enabled = current,
                        message = msgText
                    });
                    _webView.CoreWebView2.PostWebMessageAsJson(reply);
                }
                else if (msgType == "exitApp")
                {
                    ExitApplication();
                }
                else if (msgType == "installPawnIo")
                {
                    var result = await PawnIoHelper.DownloadAndInstallAsync();
                    if (result.ok)
                    {
                        await Task.Run(() => _telemetry?.ReinitializeHardware());
                    }
                    string reply = JsonSerializer.Serialize(new
                    {
                        type = "pawnIoInstallResult",
                        ok = result.ok,
                        message = result.message
                    });
                    _webView.CoreWebView2.PostWebMessageAsJson(reply);
                }
                else if (msgType == "dumpHardware")
                {
                    string path = await Task.Run(() => _telemetry?.DumpAllHardware() ?? "");
                    if (path.Length > 0) { try { System.Diagnostics.Process.Start("notepad.exe", path); } catch { } }
                }
                else if (msgType == "reloadSensors")
                {
                    await Task.Run(() => _telemetry?.ReinitializeHardware());
                }
            }
            catch { }
        };

        _webView.CoreWebView2.NavigationCompleted += (_, _) =>
        {
            try
            {
                var st = AppStateStore.Load();
                // Default OFF: reflect exact presence in Windows Startup folder
                bool startupPresent = WindowsStartupManager.IsEnabled();
                if (startupPresent != st.AutoStartEnabled)
                {
                    AppStateStore.Update(s => s.AutoStartEnabled = startupPresent);
                }
                string lang = string.Equals(st.Language, "vi", StringComparison.OrdinalIgnoreCase) ? "vi" : "en";
                _hudForm?.SetLanguage(lang);
                string initMsg = JsonSerializer.Serialize(new
                {
                    type = "initState",
                    autoStart = startupPresent,
                    language = lang,
                    hudTopMost = st.HudTopMost,
                    hudVisible = st.HudVisible,
                    mainWindowVisible = st.MainWindowVisible,
                    fanAssignments = st.FanAssignments,
                    curves = st.Curves
                });
                _webView.CoreWebView2.PostWebMessageAsJson(initMsg);
            }
            catch { }
        };
        }

        _webView.CoreWebView2.Navigate("https://app.local/index.html");
        }
        Diag.Log("InitAsync: đã điều hướng, khởi tạo cảm biến phần cứng ở luồng nền");
        _telemetry = await Task.Run(() => new HardwareTelemetry());
        if (IsDisposed)
        {
            _telemetry.Dispose();
            return;
        }
        Diag.Log("InitAsync: cảm biến sẵn sàng, bắt đầu poll");
        _mainReady = _webView.CoreWebView2 != null;

        _pollTimer.Tick += async (_, _) =>
        {
            if (_isPolling) return;
            _isPolling = true;
            try
            {
                string json = await Task.Run(() =>
                {
                    var snapshot = _telemetry!.ReadSnapshot();
                    return JsonSerializer.Serialize(new { type = "telemetry", data = snapshot });
                });

                if (_mainReady && _webView.CoreWebView2 != null)
                    _webView.CoreWebView2.PostWebMessageAsJson(json);

                _hudForm?.PushTelemetryJson(json);
            }
            catch { }
            finally
            {
                _isPolling = false;
            }
        };
        _pollTimer.Start();
    }
}
