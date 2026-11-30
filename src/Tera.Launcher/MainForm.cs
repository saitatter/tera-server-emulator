// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Tera.Launcher;

/// <summary>
/// Borderless WebView2 desktop launcher for tera-server-emulator (GF 115.02 x64).
/// Hosts ui/index.html, loads local TERA Splash.bmp dynamically as hero background,
/// runs the WM_COPYDATA LAUNCHER_CLASS IPC window, and proxies commands to the localhost GM Bridge.
/// </summary>
public sealed class MainForm : Form
{
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 0x02;

    private readonly string _defaultClient;
    private readonly string _defaultAccount;
    private readonly string _defaultHost;
    private readonly uint _defaultPort;
    private readonly string _defaultLang;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 3000 };
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(12, 15, 22) };

    private LauncherWindow? _ipcWindow;
    private CancellationTokenSource? _ipcCts;

    public MainForm(string defaultClient, string defaultAccount, string defaultHost, uint defaultPort, string defaultLang)
    {
        _defaultClient = defaultClient;
        _defaultAccount = defaultAccount;
        _defaultHost = defaultHost;
        _defaultPort = defaultPort;
        _defaultLang = defaultLang;

        Text = "TERA Server Emulator — GF 115.02 Launcher";
        Size = new Size(980, 620);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = Color.FromArgb(12, 15, 22);

        Controls.Add(_webView);

        Load += async (_, _) => await InitWebViewAsync();
        _statusTimer.Tick += async (_, _) => await PollStatusAsync();
        FormClosing += (_, _) =>
        {
            _statusTimer.Stop();
            _ipcCts?.Cancel();
            _ipcWindow?.Stop();
        };
    }

    private async Task InitWebViewAsync()
    {
        string userDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeraServerEmulator", "WebView2");
        var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
        await _webView.EnsureCoreWebView2Async(env);

        _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        _webView.CoreWebView2.Settings.AreDevToolsEnabled = true;
        _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

        string htmlPath = Path.Combine(AppContext.BaseDirectory, "ui", "index.html");
        _webView.CoreWebView2.NavigateToString(File.ReadAllText(htmlPath, Encoding.UTF8));

        _statusTimer.Start();
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string raw = e.TryGetWebMessageAsString();
            using var doc = JsonDocument.Parse(raw);
            string action = doc.RootElement.GetProperty("action").GetString() ?? string.Empty;

            switch (action)
            {
                case "ready":
                    PostJson(new
                    {
                        type = "init",
                        client = _defaultClient,
                        account = _defaultAccount,
                        host = _defaultHost,
                        port = _defaultPort,
                        lang = _defaultLang,
                        heroImage = TryLoadSplashDataUri(_defaultClient)
                    });
                    await PollStatusAsync();
                    break;

                case "drag":
                    ReleaseCapture();
                    SendMessageW(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                    break;

                case "minimize":
                    WindowState = FormWindowState.Minimized;
                    break;

                case "close":
                    Close();
                    break;

                case "browseClient":
                    using (var ofd = new OpenFileDialog { Filter = "TERA.exe|TERA.exe|Executables|*.exe" })
                    {
                        if (ofd.ShowDialog(this) == DialogResult.OK)
                        {
                            PostJson(new
                            {
                                type = "clientSelected",
                                path = ofd.FileName,
                                heroImage = TryLoadSplashDataUri(ofd.FileName)
                            });
                        }
                    }
                    break;

                case "pollStatus":
                    await PollStatusAsync();
                    break;

                case "launch":
                    await LaunchGameAsync(
                        doc.RootElement.GetProperty("client").GetString() ?? _defaultClient,
                        doc.RootElement.GetProperty("account").GetString() ?? _defaultAccount,
                        doc.RootElement.GetProperty("host").GetString() ?? _defaultHost,
                        (uint)doc.RootElement.GetProperty("port").GetInt32(),
                        doc.RootElement.GetProperty("lang").GetString() ?? _defaultLang);
                    break;

                case "gmCommand":
                    await SendGmCommandAsync(
                        doc.RootElement.GetProperty("player").GetString(),
                        doc.RootElement.GetProperty("command").GetString() ?? string.Empty);
                    break;
            }
        }
        catch (Exception ex)
        {
            PostIpcLog($"[UI Error] {ex.Message}");
        }
    }

    private async Task LaunchGameAsync(string exe, string account, string host, uint port, string lang)
    {
        if (!File.Exists(exe))
        {
            MessageBox.Show(this, $"TERA.exe not found at:\n{exe}", "Launcher Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        byte[] serverListPayload = ServerListEncoder.Encode(
        [
            new LauncherServerEntry(
                Id: 2800,
                Name: "TeraEmu-115.02",
                Category: "<font color=\"#ff7f00\">PvE</font>",
                Title: "<font color=\"#ffffff\">TeraEmu-115.02</font>",
                Queue: "<font color=\"#7f7f7f\">0</font>",
                Population: "<font color=\"#7fff7f\">Low</font>",
                Host: host,
                Port: port)
        ], lastServerId: 2800);

        _ipcCts?.Cancel();
        _ipcWindow?.Stop();
        _ipcCts = new CancellationTokenSource();
        _ipcWindow = new LauncherWindow(account, "dev-local-ticket", serverListPayload, PostIpcLog);
        await _ipcWindow.StartAsync(_ipcCts.Token);

        PostIpcLog($"[Launcher] Starting \"{exe}\" -LANGUAGEEXT={lang} -> {host}:{port} (account='{account}')");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"-LANGUAGEEXT={lang}",
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            UseShellExecute = false
        };

        var proc = Process.Start(psi);
        if (proc is null)
        {
            PostIpcLog("[Launcher] Failed to start TERA.exe.");
            return;
        }

        PostJson(new { type = "gameState", running = true });
        _ = Task.Run(async () =>
        {
            await proc.WaitForExitAsync();
            PostIpcLog($"[Launcher] TERA.exe exited with code {proc.ExitCode}.");
            PostJson(new { type = "gameState", running = false });
        });
    }

    private async Task PollStatusAsync()
    {
        try
        {
            string json = await _http.GetStringAsync("http://127.0.0.1:7802/api/status");
            using var doc = JsonDocument.Parse(json);
            int count = doc.RootElement.GetProperty("online").GetInt32();
            var players = new List<string>();
            foreach (var p in doc.RootElement.GetProperty("players").EnumerateArray())
            {
                string? name = p.GetProperty("name").GetString();
                if (!string.IsNullOrEmpty(name)) players.Add(name);
            }
            PostJson(new { type = "status", online = true, playerCount = count, players });
        }
        catch
        {
            PostJson(new { type = "status", online = false, playerCount = 0, players = Array.Empty<string>() });
        }
    }

    private async Task SendGmCommandAsync(string? player, string command)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new { Player = player, Command = command });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync("http://127.0.0.1:7802/api/command", content);
            string body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            string output = doc.RootElement.GetProperty("output").GetString() ?? body;
            PostJson(new { type = "gmResult", command, output });
        }
        catch (Exception ex)
        {
            PostJson(new { type = "gmResult", command, output = $"[ERROR] {ex.Message}" });
        }
    }

    private void PostIpcLog(string line) =>
        PostJson(new { type = "ipcLog", line = $"[{DateTime.Now:HH:mm:ss}] {line}" });

    private void PostJson(object payload)
    {
        if (IsDisposed || _webView.CoreWebView2 is null) return;
        string json = JsonSerializer.Serialize(payload);
        if (InvokeRequired)
            BeginInvoke(() => { if (!IsDisposed && _webView.CoreWebView2 is not null) _webView.CoreWebView2.PostWebMessageAsJson(json); });
        else
            _webView.CoreWebView2.PostWebMessageAsJson(json);
    }

    private static string? TryLoadSplashDataUri(string clientExePath)
    {
        try
        {
            string? binDir = Path.GetDirectoryName(clientExePath);
            if (string.IsNullOrEmpty(binDir)) return null;
            string clientDir = Directory.GetParent(binDir)?.FullName ?? binDir;
            string splashBmp = Path.Combine(clientDir, "S1Game", "Splash", "Splash.bmp");
            if (!File.Exists(splashBmp)) return null;

            using var bmp = new Bitmap(splashBmp);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}
