// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tera.Launcher.Services;

public sealed record CommitEntry(
    string Hash,
    string Date,
    string Author,
    string Badge,
    string BadgeBg,
    string BadgeFg,
    string Subject);

public sealed record ChangelogResult(
    string BranchLabel,
    string HeadHash,
    IReadOnlyList<CommitEntry> Commits);

public static partial class ChangelogService
{
    private const string GitHubCommitsApi = "https://api.github.com/repos/saitatter/tera-server-emulator/commits?per_page=40";

    private static readonly Dictionary<string, (string Bg, string Fg)> BadgePalette = new(StringComparer.OrdinalIgnoreCase)
    {
        ["feat"]     = ("#163F3A", "#4ADE80"),
        ["fix"]      = ("#453013", "#F7B955"),
        ["docs"]     = ("#15304D", "#60A5FA"),
        ["refactor"] = ("#32204A", "#C084FC"),
        ["test"]     = ("#143A4A", "#38BDF8"),
        ["ci"]       = ("#1A3647", "#2DD4BF"),
        ["chore"]    = ("#242E42", "#9FB0CC"),
    };

    public static async Task<ChangelogResult> LoadAsync(HttpClient http, CancellationToken ct = default)
    {
        string root = LauncherConfig.ResolveRepoOrBaseRoot();
        var local = await TryLoadFromGitAsync(root, ct);
        if (local is not null && local.Commits.Count > 0)
            return local;

        var remote = await TryLoadFromGitHubAsync(http, ct);
        if (remote is not null && remote.Commits.Count > 0)
            return remote;

        return new ChangelogResult("main", "local", []);
    }

    private static async Task<ChangelogResult?> TryLoadFromGitAsync(string root, CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(Path.Combine(root, ".git")))
                return null;

            string branch = (await RunGitAsync(root, "rev-parse --abbrev-ref HEAD", ct))?.Trim() ?? "main";
            string? raw = await RunGitAsync(root, "log -n 60 --date=short --pretty=format:%h%x1f%ad%x1f%an%x1f%s", ct);
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            var entries = new List<CommitEntry>();
            foreach (string line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.TrimEnd('\r').Split('\x1f');
                if (parts.Length < 4) continue;
                entries.Add(ParseCommit(parts[0], parts[1], parts[2], parts[3]));
            }

            string head = entries.Count > 0 ? entries[0].Hash : "HEAD";
            return new ChangelogResult(branch, head, entries);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<ChangelogResult?> TryLoadFromGitHubAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, GitHubCommitsApi);
            req.Headers.UserAgent.ParseAdd("TeraServerEmulator-Launcher/1.0");
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var entries = new List<CommitEntry>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string sha = item.GetProperty("sha").GetString() ?? "";
                string shortHash = sha.Length >= 7 ? sha[..7] : sha;
                var commit = item.GetProperty("commit");
                string msg = (commit.GetProperty("message").GetString() ?? "").Split('\n')[0];
                string author = commit.GetProperty("author").GetProperty("name").GetString() ?? "unknown";
                string rawDate = commit.GetProperty("author").GetProperty("date").GetString() ?? "";
                string date = rawDate.Length >= 10 ? rawDate[..10] : rawDate;
                entries.Add(ParseCommit(shortHash, date, author, msg));
            }

            string head = entries.Count > 0 ? entries[0].Hash : "main";
            return new ChangelogResult("origin/main", head, entries);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> RunGitAsync(string workDir, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = args,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        if (proc is null) return null;
        string output = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return proc.ExitCode == 0 ? output : null;
    }

    private static CommitEntry ParseCommit(string hash, string date, string author, string rawSubject)
    {
        var m = ConventionalCommitRegex().Match(rawSubject);
        if (m.Success)
        {
            string type = m.Groups[1].Value;
            string scope = m.Groups[2].Value;
            string subject = m.Groups[3].Value.Trim();
            string badge = string.IsNullOrEmpty(scope)
                ? type.ToUpperInvariant()
                : $"{type.ToUpperInvariant()}({scope})";
            var (bg, fg) = BadgePalette.TryGetValue(type, out var p) ? p : ("#242E42", "#9FB0CC");
            return new CommitEntry(hash, date, author, badge, bg, fg, subject);
        }

        return new CommitEntry(hash, date, author, "COMMIT", "#242E42", "#9FB0CC", rawSubject.Trim());
    }

    [GeneratedRegex(@"^([a-zA-Z]+)(?:\(([^)]+)\))?!?:\s*(.+)$")]
    private static partial Regex ConventionalCommitRegex();
}
