using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;

namespace UAD.Input.Services
{
    public class SolidWorksConnection
    {
        private ISldWorks _swApp;

        public ISldWorks Application
        {
            get { return _swApp; }
        }

        public string LastError { get; private set; }

        /// <summary>True if this Connect call launched a new SolidWorks process.</summary>
        public bool LaunchedNewSession { get; private set; }

        public bool Connect(bool startIfNotRunning = true)
        {
            LaunchedNewSession = false;
            try
            {
                // 1. Attach immediately if SolidWorks is already running.
                if (TryAttachRunning(out _swApp))
                {
                    LastError = null;
                    return true;
                }

                if (!startIfNotRunning)
                {
                    LastError = "SolidWorks chưa được khởi chạy.";
                    return false;
                }

                // 2. If a SLDWORKS process is already starting up, wait for it instead of
                //    launching a duplicate instance (which triggers the journal-file warning).
                Process existing = Process.GetProcessesByName("SLDWORKS").FirstOrDefault();
                Process launched = null;
                if (existing == null)
                {
                    string exe = FindSolidWorksExecutable();
                    if (exe == null)
                    {
                        LastError = "Không tìm thấy SolidWorks. Hãy kiểm tra SolidWorks đã được cài đặt.";
                        return false;
                    }

                    launched = Process.Start(new ProcessStartInfo(exe)
                    {
                        UseShellExecute = true
                    });
                    if (launched == null)
                    {
                        LastError = "Không thể khởi chạy SLDWORKS.exe.";
                        return false;
                    }
                    LaunchedNewSession = true;
                }

                // 3. Poll ROT up to 120 seconds until SolidWorks registers SldWorks.Application.
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(120))
                {
                    if (launched != null && launched.HasExited)
                    {
                        LastError = "SolidWorks đã tự đóng trong quá trình khởi động.";
                        return false;
                    }
                    Thread.Sleep(500);
                    if (TryAttachRunning(out _swApp))
                    {
                        try { _swApp.Visible = true; } catch { }
                        WaitForStartupReady(_swApp, sw);
                        LastError = null;
                        return true;
                    }
                }

                LastError = "Hết thời gian chờ SolidWorks khởi động (120 giây).";
                return false;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _swApp = null;
                return false;
            }
        }

        public bool IsConnected()
        {
            return _swApp != null;
        }

        private static bool TryAttachRunning(out ISldWorks app)
        {
            try
            {
                app = Marshal.GetActiveObject("SldWorks.Application") as ISldWorks;
                return app != null;
            }
            catch (COMException)
            {
                app = null;
                return false;
            }
        }

        private static void WaitForStartupReady(ISldWorks app, Stopwatch overall)
        {
            while (overall.Elapsed < TimeSpan.FromSeconds(120))
            {
                try
                {
                    if (app.StartupProcessCompleted) return;
                }
                catch
                {
                    return;
                }
                Thread.Sleep(300);
            }
        }

        public static string FindSolidWorksExecutable()
        {
            // 1. Check SolidWorks registry keys (supports both "SolidWorks Folder" and "SldWorksDir").
            foreach (string root in new[]
            {
                @"SOFTWARE\SolidWorks",
                @"SOFTWARE\WOW6432Node\SolidWorks"
            })
            {
                try
                {
                    using (RegistryKey baseKey = Registry.LocalMachine.OpenSubKey(root))
                    {
                        if (baseKey == null) continue;
                        foreach (string version in baseKey.GetSubKeyNames()
                            .OrderByDescending(v => v, StringComparer.OrdinalIgnoreCase))
                        {
                            using (RegistryKey setupKey = baseKey.OpenSubKey(version + @"\Setup"))
                            {
                                if (setupKey == null) continue;
                                foreach (string valueName in new[] { "SolidWorks Folder", "SldWorksDir" })
                                {
                                    string dir = setupKey.GetValue(valueName) as string;
                                    if (string.IsNullOrWhiteSpace(dir)) continue;
                                    string candidate = Path.Combine(dir, "SLDWORKS.exe");
                                    if (File.Exists(candidate)) return candidate;
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            // 2. Fallback: COM LocalServer32 registration for SldWorks.Application.
            try
            {
                using (RegistryKey clsidKey = Registry.ClassesRoot.OpenSubKey(@"SldWorks.Application\CLSID"))
                {
                    string clsid = clsidKey?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(clsid))
                    {
                        using (RegistryKey serverKey = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + clsid + @"\LocalServer32"))
                        {
                            string raw = serverKey?.GetValue(null) as string;
                            if (!string.IsNullOrWhiteSpace(raw))
                            {
                                string cleaned = raw.Trim().Trim('"');
                                int exeIdx = cleaned.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                                if (exeIdx > 0) cleaned = cleaned.Substring(0, exeIdx + 4);
                                if (File.Exists(cleaned)) return cleaned;
                            }
                        }
                    }
                }
            }
            catch { }

            // 3. Standard default installation path.
            const string defaultPath = @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\SLDWORKS.exe";
            if (File.Exists(defaultPath)) return defaultPath;

            return null;
        }
    }
}
