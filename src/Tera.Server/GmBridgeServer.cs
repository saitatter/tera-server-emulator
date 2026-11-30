// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;

namespace Tera.Server;

/// <summary>
/// Localhost-only HTTP JSON GM Bridge (default http://127.0.0.1:7802/) for Tera.Launcher's GM tab.
/// </summary>
public sealed class GmBridgeServer
{
    internal const string Prefix = "http://127.0.0.1:7802/";
    private readonly string _prefix;
    private readonly ServerConfig _config;
    private readonly WorldManager _world;
    private readonly GmCommandService _gm;

    public GmBridgeServer(string prefix, ServerConfig config, WorldManager world, GmCommandService gm)
    {
        _prefix = prefix;
        _config = config;
        _world = world;
        _gm = gm;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add(_prefix);
        try
        {
            listener.Start();
            Console.WriteLine($"GM Bridge   : {_prefix} (localhost-only)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GM Bridge   : disabled ({ex.Message})");
            return;
        }

        using var reg = ct.Register(() => { try { listener.Stop(); } catch { } });

        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync();
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (ctx.Request.HttpMethod == "GET" && path == "/shop")
            {
                byte[] page = "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>Local item shop</title><h1>Local item shop</h1><p>No products are available on this server.</p></html>"u8.ToArray();
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = page.Length;
                await ctx.Response.OutputStream.WriteAsync(page, ct);
                return;
            }
            if (ctx.Request.HttpMethod == "GET" && path == "/api/status")
            {
                var players = _world.GetOnlineSessions()
                    .Select(s => new
                    {
                        name = s.ActiveCharacter?.Name,
                        zone = s.CurrentZoneId,
                        x = MathF.Round(s.X, 1),
                        y = MathF.Round(s.Y, 1),
                        z = MathF.Round(s.Z, 1),
                        level = s.Level
                    }).Where(p => p.name is not null).ToList();

                await WriteJsonAsync(ctx.Response, new { server = _config.ServerName, online = players.Count, players });
                return;
            }

            if (ctx.Request.HttpMethod == "POST" && path == "/api/command")
            {
                using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                string body = await sr.ReadToEndAsync(ct);
                var req = JsonSerializer.Deserialize<GmCommandRequest>(body);

                if (req is null || string.IsNullOrWhiteSpace(req.Command))
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJsonAsync(ctx.Response, new { ok = false, output = "Missing command." });
                    return;
                }

                var target = _world.FindByCharacterName(req.Player);
                string output = target is null
                    ? await _gm.ExecuteAsync(null, req.Command, ct)
                    : await target.RunInWorldAsync(target.ZoneVisit, async () =>
                    {
                        string result = await _gm.ExecuteAsync(target, req.Command, ct);
                        await target.SendSystemChatAsync($"[GM] {result}", ct);
                        return result;
                    }, "No target player online.", ct);

                await WriteJsonAsync(ctx.Response, new { ok = true, output });
                return;
            }

            ctx.Response.StatusCode = 404;
            await WriteJsonAsync(ctx.Response, new { ok = false, output = "Not found." });
        }
        catch (Exception ex)
        {
            try
            {
                ctx.Response.StatusCode = 500;
                await WriteJsonAsync(ctx.Response, new { ok = false, output = ex.Message });
            }
            catch { }
        }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, object payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
    }

    private sealed record GmCommandRequest(string? Player, string Command);
}
