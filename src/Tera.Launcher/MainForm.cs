// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Tera.Launcher;

/// <summary>
/// Desktop GUI Launcher for tera-server-emulator (GF 115.02 x64) with Server/Launch,
/// GM Commands (via localhost GM Bridge http://127.0.0.1:7802), and IPC Logs tabs.
/// </summary>
public sealed class MainForm : Form
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 3000 };

    private readonly TextBox _txtClientPath;
    private readonly TextBox _txtAccount;
    private readonly TextBox _txtHost;
    private readonly TextBox _txtPort;
    private readonly ComboBox _cmbLang;
    private readonly Label _lblServerStatus;
    private readonly Button _btnLaunch;

    private readonly ComboBox _cmbPlayers;
    private readonly NumericUpDown _numLevel;
    private readonly TextBox _txtSpawnHz;
    private readonly TextBox _txtSpawnTid;
    private readonly TextBox _txtCustomCmd;
    private readonly TextBox _txtGmOutput;
    private readonly TextBox _txtIpcLog;

    private LauncherWindow? _ipcWindow;
    private CancellationTokenSource? _ipcCts;

    public MainForm(string defaultClient, string defaultAccount, string defaultHost, uint defaultPort, string defaultLang)
    {
        Text = "TERA Server Emulator — Launcher & GM Console (GF 115.02)";
        Size = new Size(760, 560);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(24, 26, 32);
        ForeColor = Color.FromArgb(235, 238, 245);
        Font = new Font("Segoe UI", 9.5f);

        var tabs = new TabControl { Dock = DockStyle.Fill };

        // ==================== TAB 1: SERVER & LAUNCH ====================
        var tabServer = new TabPage("Server & Launch") { BackColor = BackColor, ForeColor = ForeColor, Padding = new Padding(14) };

        int y = 16;
        tabServer.Controls.Add(MakeLabel("TERA.exe Path:", 16, y));
        _txtClientPath = MakeTextBox(defaultClient, 140, y - 3, 470);
        var btnBrowse = MakeButton("Browse...", 620, y - 4, 90, 28);
        btnBrowse.Click += (_, _) =>
        {
            using var ofd = new OpenFileDialog { Filter = "TERA.exe|TERA.exe|Executables|*.exe" };
            if (ofd.ShowDialog(this) == DialogResult.OK) _txtClientPath.Text = ofd.FileName;
        };
        tabServer.Controls.Add(_txtClientPath);
        tabServer.Controls.Add(btnBrowse);

        y += 42;
        tabServer.Controls.Add(MakeLabel("Account Name:", 16, y));
        _txtAccount = MakeTextBox(defaultAccount, 140, y - 3, 200);
        tabServer.Controls.Add(_txtAccount);

        tabServer.Controls.Add(MakeLabel("Language:", 370, y));
        _cmbLang = new ComboBox
        {
            Location = new Point(450, y - 3),
            Width = 100,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Color.FromArgb(36, 40, 48),
            ForeColor = ForeColor
        };
        _cmbLang.Items.AddRange(["EUR", "USA", "GER", "FRA"]);
        _cmbLang.SelectedItem = _cmbLang.Items.Contains(defaultLang) ? defaultLang : "EUR";
        tabServer.Controls.Add(_cmbLang);

        y += 42;
        tabServer.Controls.Add(MakeLabel("Server Host:", 16, y));
        _txtHost = MakeTextBox(defaultHost, 140, y - 3, 200);
        tabServer.Controls.Add(_txtHost);

        tabServer.Controls.Add(MakeLabel("Port:", 370, y));
        _txtPort = MakeTextBox(defaultPort.ToString(), 450, y - 3, 100);
        tabServer.Controls.Add(_txtPort);

        y += 50;
        _lblServerStatus = new Label
        {
            Text = "Server status: checking http://127.0.0.1:7802/api/status ...",
            Location = new Point(16, y),
            Size = new Size(690, 28),
            ForeColor = Color.FromArgb(140, 210, 255)
        };
        tabServer.Controls.Add(_lblServerStatus);

        y += 46;
        _btnLaunch = MakeButton("Play TERA (GF 115.02)", 16, y, 240, 44);
        _btnLaunch.BackColor = Color.FromArgb(46, 125, 210);
        _btnLaunch.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        _btnLaunch.Click += async (_, _) => await LaunchGameAsync();
        tabServer.Controls.Add(_btnLaunch);

        // ==================== TAB 2: GM COMMANDS ====================
        var tabGm = new TabPage("GM Commands") { BackColor = BackColor, ForeColor = ForeColor, Padding = new Padding(12) };

        int gy = 14;
        tabGm.Controls.Add(MakeLabel("Target Player:", 14, gy));
        _cmbPlayers = new ComboBox
        {
            Location = new Point(120, gy - 3),
            Width = 220,
            BackColor = Color.FromArgb(36, 40, 48),
            ForeColor = ForeColor
        };
        var btnRefresh = MakeButton("Refresh", 350, gy - 4, 90, 28);
        btnRefresh.Click += async (_, _) => await PollStatusAsync();
        tabGm.Controls.Add(_cmbPlayers);
        tabGm.Controls.Add(btnRefresh);

        gy += 40;
        tabGm.Controls.Add(MakeLabel("Quick Teleports:", 14, gy));
        int tx = 14;
        gy += 24;
        foreach (var (label, cmd) in new[]
        {
            ("Velika Plaza", "velika"),
            ("Stepstone Camp", "stepstone"),
            ("Highwatch", "highwatch"),
            ("Lumbertown", "lumbertown"),
            ("Unstuck", "unstuck"),
            ("Get Pos", "pos")
        })
        {
            var b = MakeButton(label, tx, gy, 112, 30);
            b.Click += async (_, _) => await SendGmCommandAsync(cmd);
            tabGm.Controls.Add(b);
            tx += 118;
        }

        gy += 44;
        var btnHeal = MakeButton("Full Heal (HP/MP/RE)", 14, gy, 165, 30);
        btnHeal.Click += async (_, _) => await SendGmCommandAsync("heal");
        tabGm.Controls.Add(btnHeal);

        tabGm.Controls.Add(MakeLabel("Level:", 196, gy + 5));
        _numLevel = new NumericUpDown
        {
            Location = new Point(242, gy + 2),
            Width = 62,
            Minimum = 1,
            Maximum = 70,
            Value = 65,
            BackColor = Color.FromArgb(36, 40, 48),
            ForeColor = ForeColor
        };
        var btnLevel = MakeButton("Set Level", 312, gy, 95, 30);
        btnLevel.Click += async (_, _) => await SendGmCommandAsync($"level {_numLevel.Value}");
        tabGm.Controls.Add(_numLevel);
        tabGm.Controls.Add(btnLevel);

        tabGm.Controls.Add(MakeLabel("Spawn NPC:", 424, gy + 5));
        _txtSpawnHz = MakeTextBox("63", 506, gy + 2, 48);
        _txtSpawnTid = MakeTextBox("1007", 560, gy + 2, 60);
        var btnSpawn = MakeButton("Spawn", 626, gy, 80, 30);
        btnSpawn.Click += async (_, _) => await SendGmCommandAsync($"spawn {_txtSpawnHz.Text.Trim()} {_txtSpawnTid.Text.Trim()}");
        tabGm.Controls.Add(_txtSpawnHz);
        tabGm.Controls.Add(_txtSpawnTid);
        tabGm.Controls.Add(btnSpawn);

        gy += 44;
        tabGm.Controls.Add(MakeLabel("Command:", 14, gy + 4));
        _txtCustomCmd = MakeTextBox("npcs 63", 95, gy + 1, 515);
        var btnSend = MakeButton("Run", 618, gy, 88, 28);
        btnSend.Click += async (_, _) => await SendGmCommandAsync(_txtCustomCmd.Text);
        tabGm.Controls.Add(_txtCustomCmd);
        tabGm.Controls.Add(btnSend);

        gy += 38;
        _txtGmOutput = new TextBox
        {
            Location = new Point(14, gy),
            Size = new Size(692, 235),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(16, 18, 22),
            ForeColor = Color.FromArgb(160, 240, 180),
            Font = new Font("Consolas", 9.5f)
        };
        tabGm.Controls.Add(_txtGmOutput);

        // ==================== TAB 3: IPC & LOGS ====================
        var tabLogs = new TabPage("IPC & Logs") { BackColor = BackColor, ForeColor = ForeColor, Padding = new Padding(12) };
        _txtIpcLog = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(16, 18, 22),
            ForeColor = Color.FromArgb(200, 210, 225),
            Font = new Font("Consolas", 9.5f)
        };
        tabLogs.Controls.Add(_txtIpcLog);

        tabs.TabPages.Add(tabServer);
        tabs.TabPages.Add(tabGm);
        tabs.TabPages.Add(tabLogs);
        Controls.Add(tabs);

        _statusTimer.Tick += async (_, _) => await PollStatusAsync();
        Shown += async (_, _) =>
        {
            _statusTimer.Start();
            await PollStatusAsync();
        };
        FormClosing += (_, _) =>
        {
            _statusTimer.Stop();
            _ipcCts?.Cancel();
            _ipcWindow?.Stop();
        };
    }

    private async Task LaunchGameAsync()
    {
        string exe = _txtClientPath.Text.Trim();
        if (!File.Exists(exe))
        {
            MessageBox.Show(this, $"TERA.exe not found at:\n{exe}", "Launcher Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        string host = _txtHost.Text.Trim();
        uint port = uint.TryParse(_txtPort.Text.Trim(), out uint p) ? p : 7801u;
        string account = string.IsNullOrWhiteSpace(_txtAccount.Text) ? "dev" : _txtAccount.Text.Trim();
        string lang = _cmbLang.SelectedItem?.ToString() ?? "EUR";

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
        _ipcWindow = new LauncherWindow(account, "dev-local-ticket", serverListPayload, AppendIpcLog);
        await _ipcWindow.StartAsync(_ipcCts.Token);

        AppendIpcLog($"[Launcher] Starting \"{exe}\" -LANGUAGEEXT={lang} -> {host}:{port} (account='{account}')");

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
            AppendIpcLog("[Launcher] Failed to start TERA.exe.");
            return;
        }

        _btnLaunch.Enabled = false;
        _btnLaunch.Text = $"TERA Running (PID {proc.Id})";
        _ = Task.Run(async () =>
        {
            await proc.WaitForExitAsync();
            AppendIpcLog($"[Launcher] TERA.exe exited with code {proc.ExitCode}.");
            BeginInvoke(() =>
            {
                _btnLaunch.Enabled = true;
                _btnLaunch.Text = "Play TERA (GF 115.02)";
            });
        });
    }

    private async Task PollStatusAsync()
    {
        try
        {
            string json = await _http.GetStringAsync("http://127.0.0.1:7802/api/status");
            using var doc = JsonDocument.Parse(json);
            int online = doc.RootElement.GetProperty("online").GetInt32();
            string server = doc.RootElement.GetProperty("server").GetString() ?? "TeraEmu";
            _lblServerStatus.Text = $"Server Online: {server} | Players in-world: {online} (GM Bridge OK)";
            _lblServerStatus.ForeColor = Color.FromArgb(120, 235, 150);

            string? selected = _cmbPlayers.Text;
            _cmbPlayers.Items.Clear();
            foreach (var p in doc.RootElement.GetProperty("players").EnumerateArray())
            {
                string? name = p.GetProperty("name").GetString();
                if (!string.IsNullOrEmpty(name)) _cmbPlayers.Items.Add(name);
            }
            if (!string.IsNullOrEmpty(selected) && _cmbPlayers.Items.Contains(selected))
                _cmbPlayers.SelectedItem = selected;
            else if (_cmbPlayers.Items.Count > 0 && string.IsNullOrEmpty(_cmbPlayers.Text))
                _cmbPlayers.SelectedIndex = 0;
        }
        catch
        {
            _lblServerStatus.Text = "Server Offline (start Tera.Server to enable login & GM Bridge on 127.0.0.1:7802)";
            _lblServerStatus.ForeColor = Color.FromArgb(240, 140, 120);
        }
    }

    private async Task SendGmCommandAsync(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        try
        {
            var payload = JsonSerializer.Serialize(new { Player = _cmbPlayers.Text, Command = command });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync("http://127.0.0.1:7802/api/command", content);
            string body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            string output = doc.RootElement.GetProperty("output").GetString() ?? body;
            _txtGmOutput.AppendText($"> !{command}\r\n{output}\r\n\r\n");
        }
        catch (Exception ex)
        {
            _txtGmOutput.AppendText($"> !{command}\r\n[ERROR] {ex.Message}\r\n\r\n");
        }
    }

    private void AppendIpcLog(string line)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendIpcLog(line));
            return;
        }
        _txtIpcLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}\r\n");
    }

    private static Label MakeLabel(string text, int x, int y) =>
        new() { Text = text, Location = new Point(x, y), AutoSize = true };

    private TextBox MakeTextBox(string text, int x, int y, int width) =>
        new()
        {
            Text = text,
            Location = new Point(x, y),
            Width = width,
            BackColor = Color.FromArgb(36, 40, 48),
            ForeColor = ForeColor,
            BorderStyle = BorderStyle.FixedSingle
        };

    private static Button MakeButton(string text, int x, int y, int width, int height) =>
        new()
        {
            Text = text,
            Location = new Point(x, y),
            Size = new Size(width, height),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(52, 58, 70),
            ForeColor = Color.White,
            Cursor = Cursors.Hand
        };
}
