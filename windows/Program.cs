// Cellar for Windows: a system tray app with a native Edge WebView2 window.
// Runs the Cellar server (cellar.py) in the background and matches the Mac app's layout and translucent glass.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace Cellar
{
    internal static class Program
    {
        private const string MutexName = @"Local\CellarDesktopApp";
        private const string PipeName = "CellarDesktopPipe";

        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    SignalRunningInstance(args);
                    return;
                }

                // Make WebView2 transparent before initialization so Windows 11 Mica shows through the sidebar.
                Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "00000000");

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new CellarContext(args));
            }
        }

        private static void SignalRunningInstance(string[] args)
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    client.Connect(1500);
                    var payload = (args != null && args.Length > 0)
                        ? "DROP\n" + string.Join("\n", args)
                        : "SHOW";
                    var bytes = Encoding.UTF8.GetBytes(payload);
                    client.Write(bytes, 0, bytes.Length);
                }
            }
            catch { }
        }
    }

    internal sealed class CellarContext : ApplicationContext
    {
        private readonly string token = Guid.NewGuid().ToString("N");
        private readonly string appDir = AppDomain.CurrentDomain.BaseDirectory;
        private readonly string supportDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cellar");
        private readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };

        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu;
        private readonly Control uiHost;
        private readonly System.Windows.Forms.Timer pollTimer;
        private readonly Icon appIcon;
        private readonly Icon trayConnectedDark;
        private readonly Icon trayConnectedLight;
        private readonly Icon trayOffDark;
        private readonly Icon trayOffLight;

        private Process server;
        private Uri baseUri;
        private CellarForm form;
        private string statusLine = "Starting…";
        private string serial;
        private bool connected;
        private string lastLog = "";
        private string[] pendingDropArgs;
        private volatile bool exiting;
        private int serverGen;

        public CellarContext(string[] initialArgs)
        {
            pendingDropArgs = (initialArgs != null && initialArgs.Length > 0) ? initialArgs : null;
            Directory.CreateDirectory(supportDir);

            appIcon = LoadIcon("AppIcon.ico") ?? SystemIcons.Application;
            trayConnectedDark = LoadIcon("TrayConnectedDark.ico") ?? appIcon;
            trayConnectedLight = LoadIcon("TrayConnectedLight.ico") ?? appIcon;
            trayOffDark = LoadIcon("TrayOffDark.ico") ?? appIcon;
            trayOffLight = LoadIcon("TrayOffLight.ico") ?? appIcon;

            menu = new ContextMenuStrip();
            menu.Opening += (s, e) => BuildMenu();
            uiHost = new Control();
            uiHost.CreateControl(); // Force handle creation on the STA UI thread for early marshaling.

            tray = new NotifyIcon
            {
                ContextMenuStrip = menu,
                Visible = true
            };
            tray.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) ShowWindow();
            };
            tray.BalloonTipClicked += (s, e) => ShowWindow();
            SetTrayIcon(false);

            SystemEvents.UserPreferenceChanged += OnUserPrefChanged;
            StartPipeServer();
            StartServer();

            pollTimer = new System.Windows.Forms.Timer { Interval = 4000 };
            pollTimer.Tick += (s, e) => _ = PollAsync();
            pollTimer.Start();
        }

        private static Icon LoadIcon(string name)
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = "Cellar." + name;
            using (var s = asm.GetManifestResourceStream(resName))
            {
                return s != null ? new Icon(s) : null;
            }
        }

        private static bool IsLightTaskbar()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    var val = key?.GetValue("SystemUsesLightTheme");
                    return val is int i && i == 1;
                }
            }
            catch
            {
                return false;
            }
        }

        private void OnUserPrefChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color)
            {
                RunOnUi(() => SetTrayIcon(connected));
            }
        }

        private void SetTrayIcon(bool isConnected)
        {
            var light = IsLightTaskbar();
            tray.Icon = isConnected
                ? (light ? trayConnectedLight : trayConnectedDark)
                : (light ? trayOffLight : trayOffDark);
            var tip = "Cellar: " + statusLine;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 60) + "…" : tip;
        }

        private void RunOnUi(Action action)
        {
            if (exiting) return;
            if (uiHost.InvokeRequired)
            {
                try { uiHost.BeginInvoke(action); } catch { }
                return;
            }
            action();
        }

        // MARK: single-instance pipe

        private void StartPipeServer()
        {
            var t = new Thread(() =>
            {
                while (!exiting)
                {
                    try
                    {
                        using (var pipe = new NamedPipeServerStream("CellarDesktopPipe", PipeDirection.In, 4))
                        {
                            pipe.WaitForConnection();
                            using (var reader = new StreamReader(pipe, Encoding.UTF8))
                            {
                                var msg = reader.ReadToEnd();
                                RunOnUi(() => HandlePipeMessage(msg));
                            }
                        }
                    }
                    catch
                    {
                        if (exiting) break;
                        Thread.Sleep(200);
                    }
                }
            })
            { IsBackground = true };
            t.Start();
        }

        private void HandlePipeMessage(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg)) { ShowWindow(); return; }
            var lines = msg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length > 1 && lines[0] == "DROP")
            {
                var paths = new string[lines.Length - 1];
                Array.Copy(lines, 1, paths, 0, paths.Length);
                SendDropped(paths);
            }
            else
            {
                ShowWindow();
            }
        }

        // MARK: server lifecycle

        private string ResourcePath(string rel)
        {
            var dir = appDir;
            for (int i = 0; i < 5 && !string.IsNullOrEmpty(dir); i++)
            {
                var p = Path.Combine(dir, rel);
                if (File.Exists(p)) return p;
                dir = Directory.GetParent(dir)?.FullName;
            }
            return Path.Combine(appDir, rel);
        }

        private string FindPython()
        {
            var bundled = Path.Combine(appDir, "python", "python.exe");
            if (File.Exists(bundled)) return bundled;
            return "python";
        }

        private void StartServer()
        {
            var script = ResourcePath("cellar.py");
            if (!File.Exists(script))
            {
                statusLine = "Cellar files are missing from the app folder";
                SetTrayIcon(false);
                return;
            }

            var gen = Interlocked.Increment(ref serverGen);
            var psi = new ProcessStartInfo
            {
                FileName = FindPython(),
                Arguments = $"-u \"{script}\"",
                WorkingDirectory = Path.GetDirectoryName(script) ?? appDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.EnvironmentVariables["CELLAR_NO_BROWSER"] = "1";
            psi.EnvironmentVariables["CELLAR_TOKEN"] = token;
            psi.EnvironmentVariables["CELLAR_PARENT_PID"] = Process.GetCurrentProcess().Id.ToString();
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

            try
            {
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                p.OutputDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) RunOnUi(() => HandleServerLine(e.Data)); };
                p.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) RunOnUi(() => HandleServerLine(e.Data)); };
                p.Exited += (s, e) => RunOnUi(() =>
                {
                    if (exiting || gen != serverGen) return;
                    if (p.ExitCode != 0)
                    {
                        statusLine = "Cellar stopped. Choose Restart to try again.";
                        baseUri = null;
                        connected = false;
                        SetTrayIcon(false);
                    }
                });
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                server = p;
            }
            catch (Exception ex)
            {
                statusLine = "Couldn't start: " + ex.Message;
                SetTrayIcon(false);
            }
        }

        private void HandleServerLine(string line)
        {
            if (line.StartsWith("CELLAR_NOTIFY:", StringComparison.Ordinal))
            {
                try
                {
                    var obj = json.Deserialize<Dictionary<string, object>>(line.Substring("CELLAR_NOTIFY:".Length));
                    var title = obj != null && obj.ContainsKey("title") ? Convert.ToString(obj["title"]) : "Cellar";
                    var message = obj != null && obj.ContainsKey("message") ? Convert.ToString(obj["message"]) : "";
                    if (!string.IsNullOrEmpty(message)) Notify(message, title);
                }
                catch { }
                return;
            }

            lastLog = (lastLog + line + "\n");
            if (lastLog.Length > 4000) lastLog = lastLog.Substring(lastLog.Length - 4000);

            if (baseUri == null)
            {
                var m = Regex.Match(line, @"http://127\.0\.0\.1:\d+/");
                if (m.Success)
                {
                    baseUri = new Uri(m.Value);
                    statusLine = "Looking for your phone…";
                    SetTrayIcon(false);
                    _ = PollAsync();
                    if (pendingDropArgs != null)
                    {
                        var drop = pendingDropArgs;
                        pendingDropArgs = null;
                        SendDropped(drop);
                    }
                    else
                    {
                        ShowWindow();
                    }
                }
            }
        }

        private async void RestartServer()
        {
            await StopServerAsync();
            baseUri = null;
            connected = false;
            statusLine = "Restarting…";
            SetTrayIcon(false);
            await Task.Delay(600);
            if (!exiting) StartServer();
        }

        private async Task StopServerAsync()
        {
            var p = server;
            if (p == null) return;
            server = null;
            try
            {
                if (!p.HasExited && baseUri != null)
                {
                    await RequestAsync("api/shutdown", "POST");
                    for (int i = 0; i < 20 && !p.HasExited; i++) await Task.Delay(100);
                }
            }
            catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
            try { p.Dispose(); } catch { }
        }

        // MARK: HTTP API helpers

        private async Task<Dictionary<string, object>> RequestAsync(
            string path, string method = "GET", Dictionary<string, string> query = null, object body = null)
        {
            if (baseUri == null) return null;
            var ub = new UriBuilder(new Uri(baseUri, path));
            var qs = new List<string>();
            bool hasS = false;
            if (query != null)
            {
                foreach (var kv in query)
                {
                    if (kv.Key == "s") hasS = true;
                    qs.Add(Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value ?? ""));
                }
            }
            if (!hasS && !string.IsNullOrEmpty(serial)) qs.Add("s=" + Uri.EscapeDataString(serial));
            ub.Query = string.Join("&", qs);

            using (var req = new HttpRequestMessage(method == "POST" ? HttpMethod.Post : HttpMethod.Get, ub.Uri))
            {
                req.Headers.Add("X-Token", token);
                if (method == "POST")
                {
                    var payload = body != null ? json.Serialize(body) : "{}";
                    req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                }
                try
                {
                    using (var resp = await http.SendAsync(req))
                    {
                        var text = await resp.Content.ReadAsStringAsync();
                        return json.Deserialize<Dictionary<string, object>>(text);
                    }
                }
                catch
                {
                    return null;
                }
            }
        }

        private async Task PollAsync()
        {
            if (baseUri == null || exiting) return;
            var d = await RequestAsync("api/devices");
            if (d == null) return;

            if (d.ContainsKey("adb") && d["adb"] is bool adbOk && !adbOk)
            {
                statusLine = "Android tools needed. Open Cellar to install them.";
                connected = false;
                serial = null;
                SetTrayIcon(false);
                return;
            }

            var devices = d.ContainsKey("devices") ? d["devices"] as System.Collections.ArrayList : null;
            Dictionary<string, object> firstUsable = null;
            bool hasUnauth = false;
            if (devices != null)
            {
                foreach (var item in devices)
                {
                    if (!(item is Dictionary<string, object> dev)) continue;
                    var st = dev.ContainsKey("state") ? Convert.ToString(dev["state"]) : "";
                    if (st == "device" && firstUsable == null) firstUsable = dev;
                    if (st == "unauthorized") hasUnauth = true;
                }
            }

            if (firstUsable != null)
            {
                serial = Convert.ToString(firstUsable["serial"]);
                connected = true;
                var how = Convert.ToString(firstUsable["transport"]) == "wifi" ? "Wi-Fi" : "USB";
                var model = firstUsable.ContainsKey("model") && !string.IsNullOrEmpty(Convert.ToString(firstUsable["model"]))
                    ? Convert.ToString(firstUsable["model"]) : "Phone";
                statusLine = $"{model} · {how}";
                SetTrayIcon(true);

                var info = await RequestAsync("api/info");
                if (info != null)
                {
                    var mfg = info.ContainsKey("manufacturer") ? Convert.ToString(info["manufacturer"]) : "";
                    var mdl = info.ContainsKey("model") ? Convert.ToString(info["model"]) : "";
                    var full = (mfg + " " + mdl).Trim();
                    var parts = new List<string> { string.IsNullOrEmpty(full) ? model : full };
                    if (info.ContainsKey("battery") && info["battery"] != null) parts.Add(info["battery"] + "% battery");
                    parts.Add(how);
                    statusLine = string.Join(" · ", parts);
                    SetTrayIcon(true);
                }
            }
            else if (hasUnauth)
            {
                connected = false;
                serial = null;
                statusLine = "Tap Allow on your phone";
                SetTrayIcon(false);
            }
            else
            {
                connected = false;
                serial = null;
                statusLine = "No phone connected";
                SetTrayIcon(false);
            }
        }

        // MARK: tray menu

        private void BuildMenu()
        {
            menu.Items.Clear();
            var head = new ToolStripMenuItem(statusLine) { Enabled = false };
            menu.Items.Add(head);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Open Cellar", null, (s, e) => ShowWindow()));
            menu.Items.Add(new ToolStripMenuItem("Back Up Photos Now", null, (s, e) => _ = BackupNowAsync()) { Enabled = connected });
            menu.Items.Add(new ToolStripMenuItem("Mirror Phone Screen", null, (s, e) => _ = MirrorScreenAsync()) { Enabled = connected });
            menu.Items.Add(new ToolStripMenuItem("Take Screenshot", null, (s, e) => TakeScreenshot()) { Enabled = connected });

            var controls = new ToolStripMenuItem("Phone Controls") { Enabled = connected };
            controls.DropDownItems.Add("Ring My Phone", null, (s, e) => _ = PhoneControlAsync("api/ring", null, "Ringing in about a minute. Dismiss the alarm on the phone.", "Couldn't ring the phone"));
            controls.DropDownItems.Add("Play / Pause", null, (s, e) => _ = PhoneControlAsync("api/media", new { key = "playpause" }, null, "Couldn't control the music"));
            controls.DropDownItems.Add("Next Track", null, (s, e) => _ = PhoneControlAsync("api/media", new { key = "next" }, null, "Couldn't control the music"));
            controls.DropDownItems.Add("Previous Track", null, (s, e) => _ = PhoneControlAsync("api/media", new { key = "previous" }, null, "Couldn't control the music"));
            controls.DropDownItems.Add("Do Not Disturb On", null, (s, e) => _ = PhoneControlAsync("api/dnd", new { mode = "priority" }, "Do Not Disturb is on", "Couldn't change Do Not Disturb"));
            controls.DropDownItems.Add("Do Not Disturb Off", null, (s, e) => _ = PhoneControlAsync("api/dnd", new { mode = "off" }, "Do Not Disturb is off", "Couldn't change Do Not Disturb"));
            menu.Items.Add(controls);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Open Downloads\\Cellar", null, (s, e) => OpenSaveFolder()));
            var startup = new ToolStripMenuItem("Open at Startup", null, (s, e) => ToggleStartup()) { Checked = IsStartupEnabled() };
            menu.Items.Add(startup);
            menu.Items.Add(new ToolStripMenuItem("Restart Cellar", null, (s, e) => RestartServer()));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Quit Cellar", null, (s, e) => _ = QuitAsync()));
        }

        private async Task BackupNowAsync()
        {
            var d = await RequestAsync("api/backup/run", "POST");
            if (d == null) return;
            if (d.ContainsKey("nothing")) Notify("Everything is already backed up");
            else if (d.ContainsKey("error")) Alert("Backup didn't start", Convert.ToString(d["error"]));
            else Notify("Backing up new photos…");
        }

        private async Task MirrorScreenAsync()
        {
            var d = await RequestAsync("api/mirror", "POST");
            if (d != null && d.ContainsKey("error"))
            {
                var err = Convert.ToString(d["error"]);
                if (err == "need_scrcpy")
                {
                    ShowWindow();
                    form?.EvalScript("document.getElementById('mirrorBtn')?.click()");
                }
                else
                {
                    Alert("Mirroring didn't start", err);
                }
            }
        }

        private async Task PhoneControlAsync(string path, object body, string done, string failTitle)
        {
            var d = await RequestAsync(path, "POST", null, body);
            if (d != null && d.ContainsKey("error")) Alert(failTitle, Convert.ToString(d["error"]));
            else if (!string.IsNullOrEmpty(done)) Notify(done);
        }

        private async void SendDropped(string[] paths)
        {
            if (paths == null || paths.Length == 0) return;
            if (!connected)
            {
                // Wait briefly on cold launch for adb to detect USB phone.
                for (int i = 0; i < 10 && !connected; i++) await Task.Delay(500);
            }
            if (!connected)
            {
                Notify("Plug in or connect your phone first");
                ShowWindow();
                return;
            }
            var d = await RequestAsync("api/dropfiles", "POST", null, new { paths });
            if (d != null && d.ContainsKey("id")) Notify("Sending files to phone…");
            else Notify("Couldn't send those files to the phone");
        }

        private async void TakeScreenshot()
        {
            ShowWindow();
            await Task.Delay(450);
            form?.EvalScript("document.getElementById('shotBtn')?.click()");
        }

        private void OpenSaveFolder()
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Cellar");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        private static bool IsStartupEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                {
                    return key?.GetValue("Cellar") != null;
                }
            }
            catch { return false; }
        }

        private void ToggleStartup()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true)
                    ?? Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (IsStartupEnabled()) key.DeleteValue("Cellar", false);
                    else key.SetValue("Cellar", $"\"{Application.ExecutablePath}\"");
                }
            }
            catch (Exception ex)
            {
                Alert("Couldn't change Open at Startup", ex.Message);
            }
        }

        private void Notify(string message, string title = "Cellar")
        {
            tray.ShowBalloonTip(5000, title, message, ToolTipIcon.None);
        }

        private void Alert(string title, string text)
        {
            MessageBox.Show(form, text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // MARK: window

        private void ShowWindow()
        {
            if (baseUri == null)
            {
                var detail = statusLine + (string.IsNullOrEmpty(lastLog) ? "" : "\n\n" + lastLog.Substring(Math.Max(0, lastLog.Length - 600)));
                Alert("Cellar is still starting", detail);
                return;
            }

            if (form == null || form.IsDisposed)
            {
                form = new CellarForm(baseUri, supportDir, appIcon, () =>
                {
                    // Fallback to system browser if WebView2 runtime isn't installed.
                    Process.Start(new ProcessStartInfo(baseUri.ToString()) { UseShellExecute = true });
                });
            }
            else
            {
                form.EnsureNavigated(baseUri);
            }

            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Show();
            form.Activate();
        }

        private async Task QuitAsync()
        {
            if (exiting) return;
            exiting = true;
            pollTimer.Stop();
            SystemEvents.UserPreferenceChanged -= OnUserPrefChanged;
            try { tray.Visible = false; tray.Dispose(); } catch { }
            try { uiHost.Dispose(); } catch { }
            if (form != null && !form.IsDisposed)
            {
                try { form.ForceClose(); } catch { }
            }
            await StopServerAsync();
            ExitThread();
        }
    }

    internal sealed class CellarForm : Form
    {
        private readonly string supportDir;
        private readonly Action onWebViewUnavailable;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly bool isWin11;
        private readonly bool hasMicaApi;

        private WebView2 webView;
        private Uri loadedBase;
        private bool allowClose;
        private bool isDark = true;

        public CellarForm(Uri baseUri, string supportDir, Icon appIcon, Action onWebViewUnavailable)
        {
            this.supportDir = supportDir;
            this.onWebViewUnavailable = onWebViewUnavailable;

            var build = Environment.OSVersion.Version.Build;
            isWin11 = build >= 22000;
            hasMicaApi = build >= 22621;

            Text = "Cellar";
            Icon = appIcon;
            FormBorderStyle = FormBorderStyle.Sizable;
            ControlBox = true;
            MaximizeBox = true;
            MinimizeBox = true;
            MinimumSize = new Size(860, 480);
            Size = new Size(1240, 800);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = isWin11 ? Color.Black : Color.FromArgb(17, 17, 17);
            Padding = new Padding(0, 4, 0, 0);
            RestoreBoundsFromDisk();

            webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = isWin11 ? Color.Transparent : BackColor,
            };
            Controls.Add(webView);

            Load += async (s, e) =>
            {
                ApplyDwmBackdrop();
                await InitWebViewAsync(baseUri);
            };
            FormClosing += (s, e) =>
            {
                SaveBoundsToDisk();
                if (!allowClose && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                }
            };
            SizeChanged += (s, e) =>
            {
                Padding = WindowState == FormWindowState.Maximized ? Padding.Empty : new Padding(0, 4, 0, 0);
                PostWebMessage(new { type = "winstate", maximized = WindowState == FormWindowState.Maximized });
            };
        }

        public void ForceClose()
        {
            SaveBoundsToDisk();
            allowClose = true;
            Close();
        }

        public void EnsureNavigated(Uri baseUri)
        {
            if (webView?.CoreWebView2 == null) return;
            if (loadedBase == null || loadedBase.Host != baseUri.Host || loadedBase.Port != baseUri.Port)
            {
                loadedBase = baseUri;
                webView.CoreWebView2.Navigate(AppUrl(baseUri));
            }
        }

        public void EvalScript(string js)
        {
            try { webView?.CoreWebView2?.ExecuteScriptAsync(js); } catch { }
        }

        private string AppUrl(Uri baseUri)
        {
            return baseUri.ToString().TrimEnd('/') + "/?app=1&os=win" + (isWin11 ? "" : "&mica=0");
        }

        private async Task InitWebViewAsync(Uri baseUri)
        {
            try
            {
                var udf = Path.Combine(supportDir, "WebView2");
                Directory.CreateDirectory(udf);
                var env = await CoreWebView2Environment.CreateAsync(null, udf);
                await webView.EnsureCoreWebView2Async(env);
            }
            catch (WebView2RuntimeNotFoundException)
            {
                var res = MessageBox.Show(this,
                    "Cellar needs Microsoft Edge WebView2 to display its window.\n\nOpen Microsoft's download page now, or click Cancel to open Cellar in your browser instead.",
                    "Edge WebView2 needed", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
                if (res == DialogResult.OK)
                {
                    Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true });
                }
                else
                {
                    onWebViewUnavailable?.Invoke();
                }
                Hide();
                return;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't open the Cellar window:\n" + ex.Message, "Cellar", MessageBoxButtons.OK, MessageBoxIcon.Error);
                onWebViewUnavailable?.Invoke();
                Hide();
                return;
            }

            webView.DefaultBackgroundColor = isWin11 ? Color.Transparent : BackColor;
            var settings = webView.CoreWebView2.Settings;
            settings.IsNonClientRegionSupportEnabled = true;
            settings.IsStatusBarEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;

            webView.CoreWebView2.WebMessageReceived += OnWebMessage;
            webView.CoreWebView2.NavigationStarting += (s, e) =>
            {
                if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u)
                    && (u.Scheme == "http" || u.Scheme == "https")
                    && (u.Host != baseUri.Host || u.Port != baseUri.Port))
                {
                    e.Cancel = true;
                    Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true });
                }
            };
            webView.CoreWebView2.NewWindowRequested += (s, e) =>
            {
                if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && (u.Host != baseUri.Host || u.Port != baseUri.Port))
                {
                    e.Handled = true;
                    Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true });
                }
            };

            loadedBase = baseUri;
            webView.CoreWebView2.Navigate(AppUrl(baseUri));
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> msg;
            try
            {
                msg = json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson);
            }
            catch { return; }
            if (msg == null || !msg.ContainsKey("type")) return;

            var type = Convert.ToString(msg["type"]);
            if (type == "theme")
            {
                isDark = !msg.ContainsKey("dark") || Convert.ToBoolean(msg["dark"]);
                ApplyDwmDarkMode();
                if (!isWin11)
                {
                    BackColor = isDark ? Color.FromArgb(17, 17, 17) : Color.FromArgb(250, 249, 252);
                    if (webView != null) webView.DefaultBackgroundColor = BackColor;
                }
            }
            else if (type == "win")
            {
                var action = msg.ContainsKey("action") ? Convert.ToString(msg["action"]) : "";
                if (action == "min") WindowState = FormWindowState.Minimized;
                else if (action == "max") WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                else if (action == "close") Hide();
            }
            else if (type == "pickfolder")
            {
                var id = msg.ContainsKey("id") ? Convert.ToString(msg["id"]) : "";
                var prompt = msg.ContainsKey("prompt") ? Convert.ToString(msg["prompt"]) : "Choose folder";
                string picked;
                bool ok = NativeFolderDialog.PickFolder(this.Handle, prompt, out picked);
                PostWebMessage(new { type = "pickfolder_done", id, path = ok ? picked : null });
            }
        }

        private void PostWebMessage(object obj)
        {
            try
            {
                webView?.CoreWebView2?.PostWebMessageAsJson(json.Serialize(obj));
            }
            catch { }
        }

        // MARK: DWM glass & borderless caption frame

        private void ApplyDwmBackdrop()
        {
            ApplyDwmDarkMode();
            if (!isWin11) return;

            int corner = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref corner, sizeof(int));

            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(Handle, ref margins);

            if (hasMicaApi)
            {
                int backdrop = 2; // DWMSBT_MAINWINDOW (Mica)
                DwmSetWindowAttribute(Handle, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, ref backdrop, sizeof(int));
            }
            else
            {
                int mica = 1; // Win 11 21H2 DWMWA_MICA_EFFECT
                DwmSetWindowAttribute(Handle, 1029, ref mica, sizeof(int));
            }
        }

        private void ApplyDwmDarkMode()
        {
            if (!IsHandleCreated) return;
            int darkVal = isDark ? 1 : 0;
            if (DwmSetWindowAttribute(Handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref darkVal, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(Handle, 19, ref darkVal, sizeof(int));
            }
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_NCCALCSIZE = 0x0083;
            const int WM_NCHITTEST = 0x0084;
            const int HTTOP = 12;

            if (m.Msg == WM_NCCALCSIZE && m.WParam == (IntPtr)1)
            {
                var csp = (NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(NCCALCSIZE_PARAMS));
                int fx = GetMetric(32 /* SM_CXSIZEFRAME */) + GetMetric(92 /* SM_CXPADDEDBORDER */);
                int fy = GetMetric(33 /* SM_CYSIZEFRAME */) + GetMetric(92 /* SM_CXPADDEDBORDER */);
                csp.rcNewWindow.Left += fx;
                csp.rcNewWindow.Right -= fx;
                csp.rcNewWindow.Bottom -= fy;
                if (WindowState == FormWindowState.Maximized) csp.rcNewWindow.Top += fy;
                Marshal.StructureToPtr(csp, m.LParam, false);
                m.Result = IntPtr.Zero;
                return;
            }

            if (m.Msg == WM_NCHITTEST)
            {
                base.WndProc(ref m);
                if (m.Result == (IntPtr)1 /* HTCLIENT */ && WindowState != FormWindowState.Maximized)
                {
                    var pt = PointToClient(Cursor.Position);
                    if (pt.Y <= 4) m.Result = (IntPtr)HTTOP;
                }
                return;
            }

            base.WndProc(ref m);
        }

        private int GetMetric(int index)
        {
            try
            {
                return GetSystemMetricsForDpi(index, (uint)DeviceDpi);
            }
            catch
            {
                return GetSystemMetrics(index);
            }
        }

        private void RestoreBoundsFromDisk()
        {
            try
            {
                var path = Path.Combine(supportDir, "window.json");
                if (!File.Exists(path)) return;
                var d = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
                if (d == null) return;
                int x = Convert.ToInt32(d["x"]), y = Convert.ToInt32(d["y"]);
                int w = Math.Max(860, Convert.ToInt32(d["w"])), h = Math.Max(480, Convert.ToInt32(d["h"]));
                var rect = new Rectangle(x, y, w, h);
                foreach (var scr in Screen.AllScreens)
                {
                    if (scr.WorkingArea.IntersectsWith(rect))
                    {
                        StartPosition = FormStartPosition.Manual;
                        Bounds = rect;
                        break;
                    }
                }
                if (d.ContainsKey("max") && Convert.ToBoolean(d["max"])) WindowState = FormWindowState.Maximized;
            }
            catch { }
        }

        private void SaveBoundsToDisk()
        {
            try
            {
                var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                var data = new { x = r.X, y = r.Y, w = r.Width, h = r.Height, max = WindowState == FormWindowState.Maximized };
                File.WriteAllText(Path.Combine(supportDir, "window.json"), json.Serialize(data), Encoding.UTF8);
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS { public int Left, Right, Top, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NCCALCSIZE_PARAMS { public RECT rcNewWindow, rcOldWindow, rcClient; public IntPtr lppos; }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);
    }

    internal static class NativeFolderDialog
    {
        public static bool PickFolder(IntPtr owner, string title, out string path)
        {
            path = null;
            try
            {
                var dlg = (IFileOpenDialog)new FileOpenDialogClass();
                try
                {
                    dlg.GetOptions(out uint opts);
                    dlg.SetOptions(opts | 0x00000020 /* FOS_PICKFOLDERS */ | 0x00000040 /* FOS_FORCEFILESYSTEM */);
                    if (!string.IsNullOrEmpty(title)) dlg.SetTitle(title);
                    int hr = dlg.Show(owner);
                    if (hr == unchecked((int)0x800704C7)) return false; // cancelled
                    if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                    dlg.GetResult(out IShellItem item);
                    if (item == null) return false;
                    try
                    {
                        item.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out IntPtr ptr);
                        if (ptr == IntPtr.Zero) return false;
                        try { path = Marshal.PtrToStringUni(ptr); }
                        finally { Marshal.FreeCoTaskMem(ptr); }
                        return !string.IsNullOrEmpty(path);
                    }
                    finally { Marshal.ReleaseComObject(item); }
                }
                finally { Marshal.ReleaseComObject(dlg); }
            }
            catch
            {
                using (var fb = new FolderBrowserDialog { Description = title ?? "", ShowNewFolderButton = true })
                {
                    if (fb.ShowDialog() == DialogResult.OK && !string.IsNullOrEmpty(fb.SelectedPath))
                    {
                        path = fb.SelectedPath;
                        return true;
                    }
                    return false;
                }
            }
        }

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogClass { }

        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr hwndOwner);
            [PreserveSig] int SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            [PreserveSig] int SetFileTypeIndex(uint iFileType);
            [PreserveSig] int GetFileTypeIndex(out uint piFileType);
            [PreserveSig] int Advise(IntPtr pfde, out uint pdwCookie);
            [PreserveSig] int Unadvise(uint dwCookie);
            [PreserveSig] int SetOptions(uint fos);
            [PreserveSig] int GetOptions(out uint pfos);
            [PreserveSig] int SetDefaultFolder(IShellItem psi);
            [PreserveSig] int SetFolder(IShellItem psi);
            [PreserveSig] int GetFolder(out IShellItem ppsi);
            [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
            [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            [PreserveSig] int GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            [PreserveSig] int GetResult(out IShellItem ppsi);
            [PreserveSig] int AddPlace(IShellItem psi, uint fdap);
            [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            [PreserveSig] int Close(int hr);
            [PreserveSig] int SetClientGuid(ref Guid guid);
            [PreserveSig] int ClearClientGuid();
            [PreserveSig] int SetFilter(IntPtr pFilter);
            [PreserveSig] int GetResults(out IntPtr ppenum);
            [PreserveSig] int GetSelectedItems(out IntPtr ppsai);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261c37Bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int GetParent(out IShellItem ppsi);
            [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
            [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
        }
    }
}
