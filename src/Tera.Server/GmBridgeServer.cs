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
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = LocalShopPage.HtmlBytes.Length;
                await ctx.Response.OutputStream.WriteAsync(LocalShopPage.HtmlBytes, ct);
                return;
            }
            if (ctx.Request.HttpMethod == "GET" && path == "/api/shop/catalog")
            {
                await HandleShopCatalogAsync(ctx, ct);
                return;
            }
            if (ctx.Request.HttpMethod == "POST" && path == "/api/shop/buy")
            {
                await HandleShopBuyAsync(ctx, ct);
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

    private async Task HandleShopCatalogAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var allItems = _gm.Catalog.ShopItems;
        var query = ctx.Request.QueryString;
        string category = (query["category"] ?? "All").Trim();
        string search = (query["q"] ?? string.Empty).Trim();
        int page = int.TryParse(query["page"], out int parsedPage) ? Math.Max(1, parsedPage) : 1;
        int pageSize = int.TryParse(query["pageSize"], out int parsedSize) ? Math.Clamp(parsedSize, 1, 60) : 24;

        var categoryCounts = new List<object> { new { name = "All", count = allItems.Count } };
        string[] orderedCategories = ["Costumes", "Weapon Skins", "Accessories", "Mounts", "Pets", "Consumables", "Boxes & Emotes", "Other"];
        foreach (string cat in orderedCategories)
        {
            int count = allItems.Count(item => string.Equals(item.ShopCategory, cat, StringComparison.OrdinalIgnoreCase));
            if (count > 0)
                categoryCounts.Add(new { name = cat, count });
        }

        IEnumerable<Tera.DataCenter.ShopCatalogItem> filtered = allItems;
        if (!string.IsNullOrEmpty(category) && !string.Equals(category, "All", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(item => string.Equals(item.ShopCategory, category, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(search))
        {
            bool hasId = int.TryParse(search, out int searchId);
            filtered = filtered.Where(item =>
                (hasId && item.TemplateId == searchId)
                || item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.Tooltip.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var matched = filtered.ToList();
        var pageItems = matched
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(item => new
            {
                templateId = item.TemplateId,
                name = item.Name,
                shopCategory = item.ShopCategory,
                source = item.Source,
                amount = item.Amount,
                price = item.Price,
                rareGrade = item.RareGrade,
                tooltip = item.Tooltip
            })
            .ToList();

        var players = _world.GetOnlineSessions()
            .Select(s => s.ActiveCharacter?.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        await WriteJsonAsync(ctx.Response, new
        {
            total = matched.Count,
            page,
            pageSize,
            categories = categoryCounts,
            players,
            items = pageItems
        });
    }

    private async Task HandleShopBuyAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        string body = await sr.ReadToEndAsync(ct);
        var req = JsonSerializer.Deserialize<ShopBuyRequest>(body, JsonOptions);
        if (req is null || req.TemplateId <= 0)
        {
            ctx.Response.StatusCode = 400;
            await WriteJsonAsync(ctx.Response, new { ok = false, message = "Invalid shop item request." });
            return;
        }

        var catalogItem = _gm.Catalog.FindShopItem(req.TemplateId);
        if (catalogItem is null)
        {
            ctx.Response.StatusCode = 404;
            await WriteJsonAsync(ctx.Response, new { ok = false, message = $"Shop item #{req.TemplateId} is not in the local catalog." });
            return;
        }

        var target = _world.FindByCharacterName(req.Player);
        if (target is null)
        {
            ctx.Response.StatusCode = 409;
            await WriteJsonAsync(ctx.Response, new { ok = false, message = "No matching online character found. Enter the world first." });
            return;
        }

        uint amount = (uint)Math.Clamp(req.Amount > 0 ? req.Amount : catalogItem.Amount, 1, 999);
        bool delivered = await target.RunInWorldAsync(target.ZoneVisit, async () =>
        {
            bool added = await _gm.DeliverShopItemAsync(target, (uint)catalogItem.TemplateId, amount, ct);
            if (added)
                await target.SendSystemChatAsync($"[TERA Shop] Delivered {catalogItem.Name} x{amount} to your inventory.", ct);
            return added;
        }, false, ct);

        if (!delivered)
        {
            ctx.Response.StatusCode = 409;
            await WriteJsonAsync(ctx.Response, new { ok = false, message = "Could not deliver item (inventory may be full or character left the world)." });
            return;
        }

        await WriteJsonAsync(ctx.Response, new
        {
            ok = true,
            message = $"Delivered {catalogItem.Name} x{amount} to {target.ActiveCharacter?.Name}.",
            itemName = catalogItem.Name,
            amount
        });
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static async Task WriteJsonAsync(HttpListenerResponse resp, object payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
    }

    private sealed record GmCommandRequest(string? Player, string Command);
    private sealed record ShopBuyRequest(string? Player, int TemplateId, int Amount);
}
