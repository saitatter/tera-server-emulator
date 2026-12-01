// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Tera.Launcher.Services;

namespace Tera.Launcher;

public sealed partial class MainWindow : Window
{
    private const int CommitsPerPage = 6;
    private const string RepoBaseUrl = "https://github.com/saitatter/tera-server-emulator";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _statusTimer;
    private readonly LauncherConfig _config;
    private readonly string _configPath;
    private readonly List<Process> _launchedClients = [];
    private readonly StringBuilder _ipcLogBuffer = new();
    private readonly StringBuilder _gmLogBuffer = new();

    private LauncherWindow? _ipcWindow;
    private CancellationTokenSource? _ipcCts;
    private Process? _localServerProc;

    private IReadOnlyList<CommitEntry> _commits = [];
    private int _currentPage = 1;
    private bool _initializing = true;

    public MainWindow() : this(new LauncherStartupOptions(null, null, null, null, null, null))
    {
    }

    public MainWindow(LauncherStartupOptions startup)
    {
        InitializeComponent();

        _configPath = LauncherConfig.DefaultConfigPath;
        _config = LauncherConfig.Load(_configPath);

        // Apply CLI / env overrides on top of saved config
        if (!string.IsNullOrWhiteSpace(startup.ClientExeOverride)) _config.ClientExePath = startup.ClientExeOverride;
        if (!string.IsNullOrWhiteSpace(startup.AccountOverride)) _config.Account = startup.AccountOverride;
        if (!string.IsNullOrWhiteSpace(startup.HostOverride)) _config.Host = startup.HostOverride;
        if (startup.PortOverride is > 0 and <= 65535) _config.Port = startup.PortOverride.Value;
        if (!string.IsNullOrWhiteSpace(startup.LanguageOverride)) _config.Language = startup.LanguageOverride;
        if (startup.ClientCountOverride is >= MultiboxManager.MinClients and <= MultiboxManager.MaxClients)
            _config.ClientCount = startup.ClientCountOverride.Value;

        PopulateControlsFromConfig();
        _initializing = false;

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _statusTimer.Tick += async (_, _) => await PollStatusAsync();

        Opened += async (_, _) =>
        {
            AppendIpcLog("[Launcher] Native Avalonia UI initialized.");
            UpdateClientAndMultiboxUi();
            _statusTimer.Start();
            await Task.WhenAll(LoadChangelogAsync(), PollStatusAsync());
        };

        Closing += (_, _) =>
        {
            _statusTimer.Stop();
            _ipcCts?.Cancel();
            _ipcWindow?.Stop();
            TryStopLocalServer();
        };
    }

    private void PopulateControlsFromConfig()
    {
        HostBox.Text = _config.Host;
        PortBox.Text = _config.Port.ToString();
        AccountBox.Text = _config.Account;
        ClientExeBox.Text = _config.ClientExePath;
        ClientsUpDown.Value = Math.Clamp(_config.ClientCount, MultiboxManager.MinClients, MultiboxManager.MaxClients);
        AutoTileCheck.IsChecked = _config.AutoTileMultibox;

        SelectLanguage(_config.Language);

        string displayCfg = Path.GetRelativePath(LauncherConfig.ResolveRepoOrBaseRoot(), _configPath).Replace('\\', '/');
        FooterConfigText.Text = $"Config: {displayCfg}";
        GmOutputBox.Text = "[GM] Ready. Select an online character or send a command.\n";
    }

    private void SelectLanguage(string lang)
    {
        for (int i = 0; i < LangCombo.Items.Count; i++)
        {
            if (LangCombo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Content?.ToString(), lang, StringComparison.OrdinalIgnoreCase))
            {
                LangCombo.SelectedIndex = i;
                return;
            }
        }
        LangCombo.SelectedIndex = 0;
    }

    private string CurrentHost => string.IsNullOrWhiteSpace(HostBox.Text) ? "127.0.0.1" : HostBox.Text.Trim();
    private int CurrentPort => int.TryParse(PortBox.Text, out int p) && p is > 0 and <= 65535 ? p : 7801;
    private string CurrentAccount => string.IsNullOrWhiteSpace(AccountBox.Text) ? "dev" : AccountBox.Text.Trim();
    private string CurrentClientExe => (ClientExeBox.Text ?? string.Empty).Trim();
    private int CurrentClientCount => Math.Clamp((int)(ClientsUpDown.Value ?? 1), MultiboxManager.MinClients, MultiboxManager.MaxClients);
    private string CurrentLanguage => (LangCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "EUR";

    // ═══════════════════ NAVIGATION TABS ═══════════════════

    private void SwitchTab(int index)
    {
        TabNewsPanel.IsVisible = index == 0;
        TabGmPanel.IsVisible = index == 1;
        TabLogsPanel.IsVisible = index == 2;

        SetActiveNav(NavNewsBtn, index == 0);
        SetActiveNav(NavGmBtn, index == 1);
        SetActiveNav(NavLogsBtn, index == 2);
    }

    private static void SetActiveNav(Button btn, bool active)
    {
        if (active)
        {
            if (!btn.Classes.Contains("active")) btn.Classes.Add("active");
        }
        else
        {
            btn.Classes.Remove("active");
        }
    }

    private void OnNavNewsClick(object? sender, RoutedEventArgs e) => SwitchTab(0);
    private void OnNavGmClick(object? sender, RoutedEventArgs e) => SwitchTab(1);
    private void OnNavLogsClick(object? sender, RoutedEventArgs e) => SwitchTab(2);

    // ═══════════════════ CHANGELOG ═══════════════════

    private async Task LoadChangelogAsync()
    {
        ChangelogCountText.Text = "(loading...)";
        var result = await ChangelogService.LoadAsync(_http);
        _commits = result.Commits;
        _currentPage = 1;

        BranchBadgeText.Text = $"{result.BranchLabel} ({result.HeadHash})";
        ChangelogCountText.Text = $"({_commits.Count} commits)";
        RenderChangelogPage();
    }

    private void RenderChangelogPage()
    {
        ChangelogListPanel.Children.Clear();
        PaginationPanel.Children.Clear();

        if (_commits.Count == 0)
        {
            ChangelogListPanel.Children.Add(new TextBlock
            {
                Text = "No commit history available offline.",
                Foreground = BrushOf("TextDimBrush"),
                Margin = new Thickness(4, 12)
            });
            PaginationInfoText.Text = "Page 1/1 • 0 changes";
            return;
        }

        int totalPages = Math.Max(1, (int)Math.Ceiling(_commits.Count / (double)CommitsPerPage));
        _currentPage = Math.Clamp(_currentPage, 1, totalPages);

        int start = (_currentPage - 1) * CommitsPerPage;
        int end = Math.Min(_commits.Count, start + CommitsPerPage);

        for (int i = start; i < end; i++)
        {
            ChangelogListPanel.Children.Add(BuildCommitCard(_commits[i]));
        }

        // Pagination controls
        var prevBtn = new Button { Content = "<", Classes = { "pagebtn" }, IsEnabled = _currentPage > 1 };
        prevBtn.Click += (_, _) => { _currentPage--; RenderChangelogPage(); };
        PaginationPanel.Children.Add(prevBtn);

        var pagesToShow = BuildPageNumbers(_currentPage, totalPages);
        foreach (int p in pagesToShow)
        {
            if (p == -1)
            {
                PaginationPanel.Children.Add(new TextBlock
                {
                    Text = "...",
                    Foreground = BrushOf("TextMutedBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(3, 0)
                });
                continue;
            }

            int pageNum = p;
            var btn = new Button { Content = pageNum.ToString(), Classes = { "pagebtn" } };
            if (pageNum == _currentPage) btn.Classes.Add("active");
            btn.Click += (_, _) => { _currentPage = pageNum; RenderChangelogPage(); };
            PaginationPanel.Children.Add(btn);
        }

        var nextBtn = new Button { Content = ">", Classes = { "pagebtn" }, IsEnabled = _currentPage < totalPages };
        nextBtn.Click += (_, _) => { _currentPage++; RenderChangelogPage(); };
        PaginationPanel.Children.Add(nextBtn);

        PaginationInfoText.Text = $"Page {_currentPage}/{totalPages} • {_commits.Count} changes";
    }

    private Border BuildCommitCard(CommitEntry c)
    {
        var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };

        var badge = new Border
        {
            Background = SolidColorBrush.Parse(c.BadgeBg),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(8, 2),
            Child = new TextBlock
            {
                Text = c.Badge,
                FontSize = 10.5,
                FontWeight = FontWeight.Bold,
                Foreground = SolidColorBrush.Parse(c.BadgeFg)
            }
        };
        Grid.SetColumn(badge, 0);

        var dateText = new TextBlock
        {
            Text = c.Date,
            FontSize = 11.5,
            Foreground = BrushOf("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        Grid.SetColumn(dateText, 2);

        var hashBtn = new Button
        {
            Content = c.Hash,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2, 0),
            Foreground = BrushOf("LinkBlueBrush"),
            FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
            FontSize = 11.5,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        hashBtn.Click += (_, _) => OpenUrl($"{RepoBaseUrl}/commit/{c.Hash}");
        Grid.SetColumn(hashBtn, 3);

        topRow.Children.Add(badge);
        topRow.Children.Add(dateText);
        topRow.Children.Add(hashBtn);

        var subjectText = new TextBlock
        {
            Text = c.Subject,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = BrushOf("TextMainBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 4)
        };

        var authorText = new TextBlock
        {
            Text = $"by {c.Author}",
            FontSize = 11,
            Foreground = BrushOf("TextMutedBrush")
        };

        var body = new StackPanel();
        body.Children.Add(topRow);
        body.Children.Add(subjectText);
        body.Children.Add(authorText);

        return new Border
        {
            Background = BrushOf("BgCardAltBrush"),
            BorderBrush = BrushOf("BorderBrushTera"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(12, 9),
            Child = body
        };
    }

    private static List<int> BuildPageNumbers(int current, int total)
    {
        if (total <= 6)
            return Enumerable.Range(1, total).ToList();

        var set = new SortedSet<int> { 1, total, current };
        if (current - 1 >= 1) set.Add(current - 1);
        if (current + 1 <= total) set.Add(current + 1);

        var result = new List<int>();
        int prev = 0;
        foreach (int p in set)
        {
            if (prev != 0 && p - prev > 1) result.Add(-1);
            result.Add(p);
            prev = p;
        }
        return result;
    }

    private async void OnRefreshChangelogClick(object? sender, RoutedEventArgs e) => await LoadChangelogAsync();

    // ═══════════════════ SERVER CONNECTION & STATUS ═══════════════════

    private async Task PollStatusAsync()
    {
        string host = CurrentHost;
        int port = CurrentPort;

        var (tcpOk, tcpMs) = await ProbeTcpAsync(host, port);
        var (gmOk, onlineCount, players) = await ProbeGmBridgeAsync();

        Dispatcher.UIThread.Post(() =>
        {
            if (tcpOk)
            {
                HeaderStatusDot.Fill = BrushOf("OkGreenBrush");
                HeaderStatusText.Text = $"{host}:{port} Online ({tcpMs} ms)";
                HeaderStatusText.Foreground = BrushOf("OkGreenBrush");
            }
            else
            {
                HeaderStatusDot.Fill = BrushOf("ErrRedBrush");
                HeaderStatusText.Text = $"{host}:{port} Offline";
                HeaderStatusText.Foreground = BrushOf("ErrRedBrush");
            }

            string gamePart = tcpOk ? $"Game :{port} Online ({tcpMs} ms)" : $"Game :{port} Offline";
            string gmPart = gmOk ? $"GM Bridge :7802 Online ({onlineCount} players)" : "GM Bridge :7802 Offline";
            ProbeStatusText.Text = $"{gamePart}  |  {gmPart}";
            ProbeStatusText.Foreground = tcpOk ? BrushOf("OkGreenBrush") : BrushOf("TextDimBrush");

            OnlinePlayersSummaryText.Text = players.Count > 0
                ? $"Online characters ({players.Count}): {string.Join(", ", players)}"
                : "Online characters: none";

            SyncGmTargetCombo(players);
            UpdateClientAndMultiboxUi();
        });
    }

    private static async Task<(bool Ok, long ElapsedMs)> ProbeTcpAsync(string host, int port)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
            await client.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            return (true, sw.ElapsedMilliseconds);
        }
        catch
        {
            return (false, 0);
        }
    }

    private async Task<(bool Ok, int OnlineCount, List<string> Players)> ProbeGmBridgeAsync()
    {
        var players = new List<string>();
        try
        {
            string json = await _http.GetStringAsync("http://127.0.0.1:7802/api/status");
            using var doc = JsonDocument.Parse(json);
            int count = doc.RootElement.GetProperty("online").GetInt32();
            foreach (var p in doc.RootElement.GetProperty("players").EnumerateArray())
            {
                string? name = p.GetProperty("name").GetString();
                if (!string.IsNullOrEmpty(name))
                    players.Add(name);
            }
            return (true, count, players);
        }
        catch
        {
            return (false, 0, players);
        }
    }

    private void SyncGmTargetCombo(List<string> players)
    {
        string? prev = GmTargetCombo.SelectedItem as string;
        var items = new List<string> { "(auto / active)" };
        items.AddRange(players);

        if (GmTargetCombo.ItemsSource is List<string> existing && existing.SequenceEqual(items))
            return;

        GmTargetCombo.ItemsSource = items;
        if (prev is not null && items.Contains(prev))
            GmTargetCombo.SelectedItem = prev;
        else if (players.Count > 0)
            GmTargetCombo.SelectedIndex = 1;
        else
            GmTargetCombo.SelectedIndex = 0;
    }

    private async void OnTestServerClick(object? sender, RoutedEventArgs e) => await PollStatusAsync();

    private void OnToggleLocalServerClick(object? sender, RoutedEventArgs e)
    {
        if (_localServerProc is not null && !_localServerProc.HasExited)
        {
            TryStopLocalServer();
            LocalServerBtn.Content = "Start Local Server";
            AppendIpcLog("[Server] Stopped local Tera.Server process.");
            return;
        }

        string repoRoot = LauncherConfig.ResolveRepoOrBaseRoot();
        string serverProj = Path.Combine(repoRoot, "src", "Tera.Server", "Tera.Server.csproj");
        if (!File.Exists(serverProj))
        {
            AppendIpcLog($"[Server] Could not locate {serverProj} to start locally.");
            return;
        }

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"run --project \"{serverProj}\"",
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        string? inferredDc = LauncherConfig.InferDataCenterPath(CurrentClientExe);
        if (!string.IsNullOrEmpty(inferredDc))
            psi.Environment["TERA_DATACENTER_PATH"] = inferredDc;

        try
        {
            _localServerProc = Process.Start(psi);
            if (_localServerProc is null)
            {
                AppendIpcLog("[Server] Failed to start dotnet process for Tera.Server.");
                return;
            }

            LocalServerBtn.Content = "Stop Local Server";
            AppendIpcLog($"[Server] Started Tera.Server (pid={_localServerProc.Id}).");

            _ = Task.Run(async () =>
            {
                while (_localServerProc is not null && !_localServerProc.HasExited)
                {
                    string? line = await _localServerProc.StandardOutput.ReadLineAsync();
                    if (line is null) break;
                    AppendIpcLog($"[Server] {line}");
                }
                Dispatcher.UIThread.Post(() => LocalServerBtn.Content = "Start Local Server");
            });
        }
        catch (Exception ex)
        {
            AppendIpcLog($"[Server] Error starting local server: {ex.Message}");
        }
    }

    private void TryStopLocalServer()
    {
        try
        {
            if (_localServerProc is not null && !_localServerProc.HasExited)
            {
                _localServerProc.Kill(entireProcessTree: true);
                _localServerProc.Dispose();
            }
        }
        catch { }
        finally
        {
            _localServerProc = null;
        }
    }

    // ═══════════════════ CLIENT LAUNCH & MULTIBOXING ═══════════════════

    private async void OnPlayClick(object? sender, RoutedEventArgs e)
    {
        string exe = CurrentClientExe;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            AppendIpcLog($"[Launcher] ERROR: TERA.exe not found at '{exe}'. Click Browse to select your client.");
            SwitchTab(2);
            return;
        }

        SaveCurrentConfig();

        string host = CurrentHost;
        uint port = (uint)CurrentPort;
        string lang = CurrentLanguage;
        int count = CurrentClientCount;
        var accounts = MultiboxManager.BuildAccountNames(CurrentAccount, count);

        byte[] serverListPayload = ServerListEncoder.Encode(
        [
            new LauncherServerEntry(
                Id: 2800,
                Name: "TeraEmu-115.02",
                Category: "<font color=\"#0ea5e9\">PvE</font>",
                Title: "<font color=\"#ffffff\">TeraEmu-115.02</font>",
                Queue: "<font color=\"#7f7f7f\">0</font>",
                Population: "<font color=\"#3ddc84\">Online</font>",
                Host: host,
                Port: port)
        ], lastServerId: 2800);

        // Ensure persistent LAUNCHER_CLASS IPC window is running and updated
        if (_ipcWindow is null || !_ipcWindow.IsRunning)
        {
            _ipcCts?.Cancel();
            _ipcCts = new CancellationTokenSource();
            _ipcWindow = new LauncherWindow(accounts[0], "dev-local-ticket", serverListPayload, AppendIpcLog);
            await _ipcWindow.StartAsync(_ipcCts.Token);
        }
        else
        {
            _ipcWindow.UpdateDefaults(accounts[0], "dev-local-ticket", serverListPayload);
        }

        PlayBtn.IsEnabled = false;
        try
        {
            // Release single-instance mutexes on any already-running TERA.exe processes
            var existingPids = MultiboxManager.GetRunningTeraPids();
            foreach (int existingPid in existingPids)
            {
                var closed = MultiboxManager.ReleaseInstanceMutexes(existingPid);
                if (closed.Count > 0)
                    AppendIpcLog($"[Multibox] Released mutexes in existing TERA pid={existingPid}: {string.Join(", ", closed)}");
            }

            // When launching 2+ clients, force windowed mode at tile cell resolution so TERA doesn't open fullscreen
            IReadOnlyList<TileRect>? tileRects = null;
            if (accounts.Count > 1)
            {
                tileRects = MultiboxManager.ComputeTileRects(accounts.Count);
                MultiboxManager.EnsureWindowedModeForMultibox(exe, tileRects[0].Width, tileRects[0].Height, AppendIpcLog);
            }

            var launchedPids = new List<int>();
            for (int i = 0; i < accounts.Count; i++)
            {
                string acc = accounts[i];
                string ticket = $"dev-local-ticket-{acc}";
                _ipcWindow.UpdateDefaults(acc, ticket, serverListPayload);

                string launchArgs = $"-LANGUAGEEXT={lang}";
                if (tileRects is not null)
                {
                    var r = tileRects[i];
                    var (resW, resH) = MultiboxManager.ChooseWindowedResolution(r.Width, r.Height);
                    int winX = (i % 2 == 0) ? r.X : Math.Max(0, (r.X + r.Width) - (resW + 16));
                    int winY = r.Y;
                    launchArgs += $" -WINDOWED -ResX={resW} -ResY={resH} -WinX={winX} -WinY={winY}";
                }

                AppendIpcLog($"[Launcher] Starting client {i + 1}/{accounts.Count}: \"{exe}\" {launchArgs} -> {host}:{port} (account='{acc}')");

                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = launchArgs,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
                    UseShellExecute = false
                };

                var proc = Process.Start(psi);
                if (proc is null)
                {
                    AppendIpcLog($"[Launcher] Failed to start TERA.exe for account '{acc}'.");
                    continue;
                }

                _ipcWindow.RegisterClientProcess(proc.Id, acc, ticket);
                _launchedClients.Add(proc);
                launchedPids.Add(proc.Id);

                int pid = proc.Id;
                _ = Task.Run(async () =>
                {
                    await proc.WaitForExitAsync();
                    _ipcWindow?.UnregisterClientProcess(pid);
                    AppendIpcLog($"[Launcher] TERA.exe (pid={pid}, account='{acc}') exited with code {proc.ExitCode}.");
                    Dispatcher.UIThread.Post(UpdateClientAndMultiboxUi);
                });

                if (i + 1 < accounts.Count)
                {
                    // Allow client startup & mutex creation, then release its single-instance mutexes before spawning the next
                    await Task.Delay(3500);
                    var closed = MultiboxManager.ReleaseInstanceMutexes(proc.Id);
                    if (closed.Count > 0)
                        AppendIpcLog($"[Multibox] Released mutexes in pid={proc.Id}: {string.Join(", ", closed)}");
                }
            }

            UpdateClientAndMultiboxUi();

            if (AutoTileCheck.IsChecked == true && launchedPids.Count > 1)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await MultiboxManager.WaitAndTileClientWindowsAsync(launchedPids, AppendIpcLog);
                    }
                    catch { }
                });
            }
        }
        finally
        {
            PlayBtn.IsEnabled = true;
        }
    }

    private void OnTileWindowsClick(object? sender, RoutedEventArgs e)
    {
        var pids = MultiboxManager.GetRunningTeraPids();
        int tiled = MultiboxManager.TileClientWindows(pids);
        AppendIpcLog(tiled > 0
            ? $"[Multibox] Tiled {tiled} visible TERA window(s)."
            : "[Multibox] No visible TERA client windows found to tile.");
    }

    private void OnStopClientsClick(object? sender, RoutedEventArgs e)
    {
        int stopped = 0;
        foreach (var proc in _launchedClients.ToArray())
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    stopped++;
                }
            }
            catch { }
        }
        _launchedClients.Clear();
        AppendIpcLog($"[Launcher] Stopped {stopped} launched client process(es).");
        UpdateClientAndMultiboxUi();
    }

    private async void OnBrowseClientClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select TERA.exe (GF 115.02)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("TERA Executable") { Patterns = ["TERA.exe", "*.exe"] }
            ]
        });

        if (files.Count > 0)
        {
            string? localPath = files[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(localPath))
            {
                ClientExeBox.Text = localPath;
                SaveCurrentConfig();
                UpdateClientAndMultiboxUi();
            }
        }
    }

    // ═══════════════════ GM CONSOLE ═══════════════════

    private async void OnRefreshGmClick(object? sender, RoutedEventArgs e) => await PollStatusAsync();

    private async void OnQuickGmClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Content is string cmd)
            await SendGmCommandAsync(cmd);
    }

    private async void OnSendGmClick(object? sender, RoutedEventArgs e)
    {
        string cmd = (GmInputBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cmd)) return;
        GmInputBox.Text = string.Empty;
        await SendGmCommandAsync(cmd);
    }

    private async void OnGmInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            string cmd = (GmInputBox.Text ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(cmd))
            {
                GmInputBox.Text = string.Empty;
                await SendGmCommandAsync(cmd);
            }
            e.Handled = true;
        }
    }

    private async Task SendGmCommandAsync(string command)
    {
        string? selected = GmTargetCombo.SelectedItem as string;
        string? player = string.IsNullOrWhiteSpace(selected) || selected.StartsWith('(') ? null : selected;

        try
        {
            var payload = JsonSerializer.Serialize(new { Player = player, Command = command });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync("http://127.0.0.1:7802/api/command", content);
            string body = await resp.Content.ReadAsStringAsync();
            string output = body;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("output", out var prop))
                    output = prop.GetString() ?? body;
            }
            catch { }

            AppendGmLog($"> {command}\n{output}");
        }
        catch (Exception ex)
        {
            AppendGmLog($"> {command}\n[ERROR] {ex.Message}");
        }
    }

    // ═══════════════════ CONFIG & UI UPDATES ═══════════════════

    private void OnSaveConfigClick(object? sender, RoutedEventArgs e)
    {
        SaveCurrentConfig();
        AppendIpcLog($"[Launcher] Saved configuration to {_configPath}");
    }

    private void SaveCurrentConfig()
    {
        _config.Host = CurrentHost;
        _config.Port = CurrentPort;
        _config.Account = CurrentAccount;
        _config.Language = CurrentLanguage;
        _config.ClientExePath = CurrentClientExe;
        _config.ClientCount = CurrentClientCount;
        _config.AutoTileMultibox = AutoTileCheck.IsChecked == true;
        _config.Save(_configPath);
    }

    private void OnConnectionFieldChanged(object? sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        UpdateClientAndMultiboxUi();
    }

    private void OnLanguageSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        UpdateClientAndMultiboxUi();
    }

    private void OnClientPathChanged(object? sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        UpdateClientAndMultiboxUi();
    }

    private void OnMultiboxPreviewChanged(object? sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        UpdateClientAndMultiboxUi();
    }

    private void OnClientsCountChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_initializing) return;
        UpdateClientAndMultiboxUi();
    }

    private void UpdateClientAndMultiboxUi()
    {
        bool clientFound = !string.IsNullOrWhiteSpace(CurrentClientExe) && File.Exists(CurrentClientExe);
        string ipcState = _ipcWindow?.IsRunning == true ? "IPC Active" : "IPC Ready";
        HeaderSubStatusText.Text = clientFound
            ? $"Client Verified • {ipcState}"
            : $"Client Not Set • {ipcState}";
        HeaderSubStatusText.Foreground = clientFound ? BrushOf("OkGreenBrush") : BrushOf("WarnAmberBrush");

        int count = CurrentClientCount;
        var accounts = MultiboxManager.BuildAccountNames(CurrentAccount, count);
        MultiboxAccountsText.Text = count == 1
            ? $"Launch queue (1 client): {accounts[0]}"
            : $"Multibox queue ({count} clients): {string.Join(", ", accounts)}";

        PlayBtn.Content = count == 1 ? "▶  PLAY TERA" : $"▶  PLAY TERA ({count}x)";

        int runningCount = MultiboxManager.GetRunningTeraPids().Count;
        RunningClientsText.Text = $"Active TERA.exe processes: {runningCount}";
        StopClientsBtn.IsEnabled = _launchedClients.Any(p => { try { return !p.HasExited; } catch { return false; } });
    }

    // ═══════════════════ LOGGING & HELPERS ═══════════════════

    private void OnClearLogsClick(object? sender, RoutedEventArgs e)
    {
        _ipcLogBuffer.Clear();
        IpcLogBox.Text = string.Empty;
    }

    private void AppendIpcLog(string line)
    {
        string formatted = $"[{DateTime.Now:HH:mm:ss}] {line}";
        Dispatcher.UIThread.Post(() =>
        {
            _ipcLogBuffer.AppendLine(formatted);
            if (_ipcLogBuffer.Length > 32_000)
                _ipcLogBuffer.Remove(0, _ipcLogBuffer.Length - 24_000);
            IpcLogBox.Text = _ipcLogBuffer.ToString();
            IpcLogBox.CaretIndex = IpcLogBox.Text.Length;
        });
    }

    private void AppendGmLog(string line)
    {
        string formatted = $"[{DateTime.Now:HH:mm:ss}] {line}";
        Dispatcher.UIThread.Post(() =>
        {
            _gmLogBuffer.AppendLine(formatted);
            GmOutputBox.Text = _gmLogBuffer.ToString();
            GmOutputBox.CaretIndex = GmOutputBox.Text.Length;
        });
    }

    private IBrush BrushOf(string resourceKey)
    {
        if (Application.Current?.TryFindResource(resourceKey, out object? value) == true && value is IBrush brush)
            return brush;
        return Brushes.White;
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }
}
