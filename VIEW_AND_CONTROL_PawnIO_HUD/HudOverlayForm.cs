using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CleanFanControl;

public sealed class HudOverlayForm : Form
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private readonly WebView2 _hudWebView = new() { Dock = DockStyle.Fill };
    private readonly Action _onToggleMainWindow;
    private bool _isReady;
    private bool _alwaysOnTop = true;
    private int _lastAppliedWidth;
    private int _lastAppliedHeight;
    private bool _isInitializing = true;
    private bool _isExpanded;
    private int _collapsedY;

    public bool AlwaysOnTop
    {
        get => _alwaysOnTop;
        set
        {
            _alwaysOnTop = value;
            ApplyTopMostState();
        }
    }

    public HudOverlayForm(Action onToggleMainWindow)
    {
        _onToggleMainWindow = onToggleMainWindow;
        var saved = AppStateStore.Load();
        _alwaysOnTop = saved.HudTopMost;

        Text = "VIEW & CONTROL HUD";
        try
        {
            string icoFile = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoFile)) Icon = new Icon(icoFile);
        }
        catch { }
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = _alwaysOnTop;
        Width = Math.Clamp(saved.HudWidth ?? 960, 420, 1920);
        Height = 48;
        BackColor = Color.FromArgb(16, 20, 24);
        StartPosition = FormStartPosition.Manual;

        Location = ResolveInitialLocation(saved, Width, Height);

        Controls.Add(_hudWebView);
        ApplyRoundedCorners();
        Resize += (_, _) =>
        {
            ApplyRoundedCorners();
            if (!_isInitializing && !_isExpanded) SaveCurrentLocation();
        };
        Shown += (_, _) =>
        {
            ApplyTopMostState();
            _isInitializing = false;
            _collapsedY = Location.Y;
            SaveCurrentLocation();
        };
        LocationChanged += (_, _) =>
        {
            if (_isInitializing || _isExpanded) return;
            _collapsedY = Location.Y;
            SaveCurrentLocation();
        };
        Load += async (_, _) => await InitHudAsync();
    }

    private static Point ResolveInitialLocation(AppStateData saved, int width, int height)
    {
        if (saved.HudX.HasValue && saved.HudY.HasValue)
        {
            var pt = new Point(saved.HudX.Value, saved.HudY.Value);
            // Cho phép tọa độ âm hoặc đa màn hình miễn còn chạm vào vùng hiển thị của ít nhất 1 màn hình (Bounds hoặc WorkingArea)
            var testRect = new Rectangle(pt.X, pt.Y, Math.Min(width, 240), height);
            bool visibleOnAnyScreen = Screen.AllScreens.Any(s =>
                s.WorkingArea.IntersectsWith(testRect) || s.Bounds.IntersectsWith(testRect));
            if (visibleOnAnyScreen)
            {
                return pt;
            }
        }

        var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        return new Point(Math.Max(12, screen.Left + (screen.Width - width) / 2), screen.Top + 12);
    }

    public void ReapplySavedLocation()
    {
        var saved = AppStateStore.Load();
        if (saved.HudWidth.HasValue && saved.HudWidth.Value >= 420)
        {
            Width = Math.Clamp(saved.HudWidth.Value, 420, 1920);
        }
        Location = ResolveInitialLocation(saved, Width, Height);
    }

    public void SaveCurrentLocation()
    {
        if (_isExpanded) return;
        int x = Location.X;
        int y = Location.Y;
        int w = Width;
        AppStateStore.Update(s =>
        {
            s.HudX = x;
            s.HudY = y;
            s.HudWidth = w;
        });
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_TOPMOST = 0x00000008;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    public void ApplyTopMostState()
    {
        TopMost = _alwaysOnTop;
        if (IsHandleCreated)
        {
            SetWindowPos(
                Handle,
                _alwaysOnTop ? HWND_TOPMOST : HWND_NOTOPMOST,
                0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | (Visible ? SWP_SHOWWINDOW : 0u));
        }
    }

    private void ApplyRoundedCorners()
    {
        if (_lastAppliedWidth == Width && _lastAppliedHeight == Height && Region != null) return;
        _lastAppliedWidth = Width;
        _lastAppliedHeight = Height;

        if (_isExpanded || Height > 60)
        {
            // Cho phép cả thanh pill trên cùng và khung popup lớn phía dưới hiển thị trọn vẹn
            int r = 20;
            using var path = new GraphicsPath();
            path.AddArc(0, 0, r, r, 180, 90);
            path.AddArc(Width - r, 0, r, r, 270, 90);
            path.AddArc(Width - r, Height - r, r, r, 0, 90);
            path.AddArc(0, Height - r, r, r, 90, 90);
            path.CloseFigure();
            var oldRegion = Region;
            Region = new Region(path);
            oldRegion?.Dispose();
            return;
        }

        int radius = Height;
        using var path2 = new GraphicsPath();
        path2.AddArc(0, 0, radius, radius, 180, 90);
        path2.AddArc(Width - radius, 0, radius, radius, 270, 90);
        path2.AddArc(Width - radius, Height - radius, radius, radius, 0, 90);
        path2.AddArc(0, Height - radius, radius, radius, 90, 90);
        path2.CloseFigure();
        var oldRegion2 = Region;
        Region = new Region(path2);
        oldRegion2?.Dispose();
    }

    private async Task InitHudAsync()
    {
        string hudProfile = Path.Combine(AppConfigPaths.DataDir, "WebView2_Hud");
        try { Directory.CreateDirectory(hudProfile); } catch { }
        try
        {
            if (!IsHandleCreated) CreateControl();
            var env = await CoreWebView2Environment.CreateAsync(null, hudProfile);
            await _hudWebView.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            Diag.Log("InitHudAsync WebView2 lỗi: " + ex.Message);
            return;
        }
        if (_hudWebView.CoreWebView2 == null) return;
        _hudWebView.DefaultBackgroundColor = Color.FromArgb(16, 20, 24);
        _hudWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        _hudWebView.CoreWebView2.Settings.IsZoomControlEnabled = false;

        _hudWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "app.local",
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            CoreWebView2HostResourceAccessKind.Allow);

        _hudWebView.CoreWebView2.WebMessageReceived += (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                if (!doc.RootElement.TryGetProperty("type", out var t)) return;
                string? msgType = t.GetString();

                if (msgType == "moveHudBy")
                {
                    int dx = doc.RootElement.GetProperty("dx").GetInt32();
                    int dy = doc.RootElement.GetProperty("dy").GetInt32();
                    Location = new Point(Location.X + dx, Location.Y + dy);
                }
                else if (msgType == "toggleMainWindow")
                {
                    _onToggleMainWindow();
                }
                else if (msgType == "resizeHud")
                {
                    int targetW = Math.Clamp(doc.RootElement.GetProperty("width").GetInt32(), 420, 1600);
                    int targetH = doc.RootElement.TryGetProperty("height", out var hProp)
                        ? Math.Clamp(hProp.GetInt32(), 48, 720)
                        : 48;
                    bool expand = targetH > 60;

                    if (expand && !_isExpanded)
                    {
                        _collapsedY = Location.Y;
                    }

                    _isExpanded = expand;

                    // Nếu HUD nằm sát đáy màn hình, tự đẩy popup bung lên phía trên thay vì bị che khuất
                    var scr = Screen.FromControl(this).WorkingArea;
                    int desiredY = _collapsedY;
                    bool openUpward = false;
                    if (expand && (_collapsedY + targetH > scr.Bottom - 8) && (_collapsedY - (targetH - 48) >= scr.Top + 4))
                    {
                        desiredY = _collapsedY - (targetH - 48);
                        openUpward = true;
                    }

                    if (Math.Abs(Width - targetW) > 2 || Math.Abs(Height - targetH) > 2 || Location.Y != desiredY)
                    {
                        SetBounds(Location.X, desiredY, targetW, targetH);
                        ApplyRoundedCorners();
                        if (_hudWebView.CoreWebView2 != null)
                        {
                            _hudWebView.CoreWebView2.PostWebMessageAsJson(
                                JsonSerializer.Serialize(new { type = "hudPlacement", openUpward }));
                        }
                    }
                }
            }
            catch { }
        };

        _hudWebView.CoreWebView2.NavigationCompleted += (_, _) =>
        {
            SetLanguage(AppStateStore.Load().Language);
        };
        _hudWebView.CoreWebView2.Navigate("https://app.local/hud.html");
        _isReady = true;
        ReapplySavedLocation();
        ApplyTopMostState();
    }

    public void SetLanguage(string lang)
    {
        if (!_isReady || _hudWebView.CoreWebView2 == null) return;
        string normalized = string.Equals(lang, "vi", StringComparison.OrdinalIgnoreCase) ? "vi" : "en";
        _hudWebView.CoreWebView2.PostWebMessageAsJson(
            JsonSerializer.Serialize(new { type = "setLanguage", lang = normalized }));
    }

    public void PushTelemetryJson(string json)
    {
        if (!_isReady || _hudWebView.CoreWebView2 == null || !Visible) return;
        if (_alwaysOnTop && IsHandleCreated)
        {
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        _hudWebView.CoreWebView2.PostWebMessageAsJson(json);
    }
}
