using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;

namespace CleanFanControl;

public static class PawnIoHelper
{
    public static (bool installed, bool running, string version) GetStatus()
    {
        try
        {
            string version = "";
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO")
                         ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            if (key != null)
            {
                version = key.GetValue("DisplayVersion")?.ToString() ?? "";
            }

            bool serviceExists = false;
            bool running = false;
            foreach (var svc in ServiceController.GetDevices())
            {
                if (svc.ServiceName.Equals("PawnIO", StringComparison.OrdinalIgnoreCase))
                {
                    serviceExists = true;
                    running = svc.Status == ServiceControllerStatus.Running;
                    break;
                }
            }

            return (serviceExists || !string.IsNullOrEmpty(version), running, version);
        }
        catch
        {
            return (false, false, "");
        }
    }

    public static async Task<(bool ok, string message)> DownloadAndInstallAsync()
    {
        try
        {
            string tempExe = Path.Combine(Path.GetTempPath(), "PawnIO_setup.exe");
            using (var http = new HttpClient())
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("VIEW-AND-CONTROL/1.0");
                var bytes = await http.GetByteArrayAsync("https://pawnio.eu/PawnIO_setup.exe");
                await File.WriteAllBytesAsync(tempExe, bytes);
            }

            var psi = new ProcessStartInfo
            {
                FileName = tempExe,
                Arguments = "-install -silent",
                UseShellExecute = true,
                Verb = "runas"
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                await proc.WaitForExitAsync();
            }

            var st = GetStatus();
            if (st.installed)
            {
                return (true, $"PawnIO installed successfully! {(string.IsNullOrEmpty(st.version) ? "" : "(" + st.version + ")")}");
            }
            return (false, "PawnIO installer completed, but the PawnIO service is not active yet. Please reboot your PC if needed.");
        }
        catch (Exception ex)
        {
            return (false, "Failed to download/install PawnIO: " + ex.Message);
        }
    }
}
