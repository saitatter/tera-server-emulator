// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server.Handlers;

namespace Tera.Server;

/// <summary>
/// Shared GM command processor used by both in-game '!' chat commands and the localhost GM Bridge API
/// (following the darkblood-server-emulator gm_commands / gm_bridge architecture).
/// </summary>
public sealed class GmCommandService
{
    private readonly WorldManager _world;
    private readonly WorldHandlers _worldHandlers;
    private readonly GameDataCatalog _catalog;
    private readonly InventoryHandlers? _inventoryHandlers;
    private readonly SocialHandlers? _socialHandlers;

    public GmCommandService(
        WorldManager world,
        WorldHandlers worldHandlers,
        GameDataCatalog catalog,
        InventoryHandlers? inventoryHandlers = null,
        SocialHandlers? socialHandlers = null)
    {
        _world = world;
        _worldHandlers = worldHandlers;
        _catalog = catalog;
        _inventoryHandlers = inventoryHandlers;
        _socialHandlers = socialHandlers;
    }

    public GameDataCatalog Catalog => _catalog;

    public Task<bool> DeliverShopItemAsync(ClientSession target, uint templateId, uint amount, CancellationToken ct) =>
        _inventoryHandlers is null
            ? Task.FromResult(false)
            : _inventoryHandlers.GiveItemAsync(target, templateId, amount, ct);

    public async Task<string> ExecuteAsync(ClientSession? target, string rawCommand, CancellationToken ct)
    {
        string trimmed = rawCommand.Trim().TrimStart('!', '/');
        if (trimmed.Length == 0)
            return "Empty command.";

        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts[0].ToLowerInvariant();

        if (cmd == "players")
        {
            var online = _world.GetOnlineSessions()
                .Select(s => s.ActiveCharacter is { } character
                    ? $"{character.Name} (zone={s.CurrentZoneId}, {s.X:F0},{s.Y:F0},{s.Z:F0})" : null)
                .Where(s => s is not null)
                .ToList();
            return online.Count == 0 ? "No players online." : $"Online ({online.Count}): {string.Join(" | ", online)}";
        }

        if (cmd == "broadcast" && parts.Length >= 2)
        {
            string msg = trimmed["broadcast".Length..].Trim();
            byte[] wire = new SChatPacket(0, 0, "GM", $"<FONT>{msg}</FONT>", IsGm: true).Encode((ushort)GameOpcode.S_CHAT);
            await _world.BroadcastAllAsync(wire, ct);
            return $"Broadcast sent: {msg}";
        }

        if (cmd == "npcs" && parts.Length >= 2 && int.TryParse(parts[1], out int listHz))
        {
            var found = _catalog.FindNpcsByZone(listHz, limit: 8).ToList();
            return found.Count == 0
                ? $"No visible NPCs found for huntingZoneId={listHz}."
                : $"Zone {listHz} NPCs: {string.Join(" | ", found.Select(n => $"{n.TemplateId}:{n.Name}"))}";
        }

        if (target is null || target.ActiveCharacter is null)
            return "No target player online.";

        switch (cmd)
        {
            case "pos":
                return $"Zone={target.CurrentZoneId} X={target.X:F1} Y={target.Y:F1} Z={target.Z:F1} Heading={target.Heading}";

            // Verified ground-level coordinates from DataCenter spawns.tsv
            case "velika":
                await _worldHandlers.TeleportAsync(target, 7005, 889f, 4132f, 1777f, ct);
                return "Teleported to Velika (zone 7005: 889, 4132, 1777).";

            case "highwatch":
                await _worldHandlers.TeleportAsync(target, 7031, -20998f, -11009f, -1429f, ct);
                return "Teleported to Highwatch (zone 7031).";

            case "lumbertown":
                await _worldHandlers.TeleportAsync(target, 7001, 93291f, -23884f, 1681f, ct);
                return "Teleported to Arcadia/Lumbertown (zone 7001).";

            case "stepstone":
                await _worldHandlers.TeleportAsync(target, 5, 17631f, 2250f, -4421f, ct);
                return "Teleported to Stepstone Isle Camp (zone 5: 17631, 2250, -4421).";

            case "unstuck":
                await _worldHandlers.TeleportAsync(target, 5, 16260f, 1253f, -4410f, ct);
                return "Unstuck -> Stepstone Isle spawn (zone 5).";

            case "tp" when parts.Length >= 5
                && int.TryParse(parts[1], out int zone)
                && float.TryParse(parts[2], CultureInfo.InvariantCulture, out float x)
                && float.TryParse(parts[3], CultureInfo.InvariantCulture, out float y)
                && float.TryParse(parts[4], CultureInfo.InvariantCulture, out float z):
                return await _worldHandlers.TeleportAsync(target, zone, x, y, z, ct)
                    ? $"Teleported to zone {zone} ({x:F1}, {y:F1}, {z:F1})."
                    : "Invalid teleport destination.";

            case "spawn" when parts.Length >= 3
                && int.TryParse(parts[1], out int hzId)
                && int.TryParse(parts[2], out int npcTid):
            {
                if (_catalog.TryGetNpc(hzId, npcTid, out var npc) && npc is not null)
                {
                    await _worldHandlers.SpawnNpcNearPlayerAsync(target, npc, 120f, 0f, ct);
                    return $"Spawned '{npc.Name}' (hz={npc.HuntingZoneId}, tid={npc.TemplateId}, shape={npc.ShapeId}).";
                }
                return $"NPC not found (hz={hzId}, tid={npcTid}). Try !npcs {hzId}";
            }

            case "heal":
                target.RestoreFullVitals();
                target.PersistProgression();
                await target.SendPacketAsync(target.BuildStatUpdatePacket().Encode(), ct);
                await target.SendPacketAsync(new SPlayerChangeStaminaPacket { Current = 1000, Max = 1000 }.Encode(), ct);
                await target.SendPacketAsync(new SPlayerChangeMpPacket { Current = target.CurrentMp, Max = target.MaxMp, Target = target.GameId, Source = target.GameId }.Encode(), ct);
                return "Restored HP/MP/Stamina/RE to 100%.";

            case "level" when parts.Length >= 2 && int.TryParse(parts[1], out int newLevel):
            {
                target.SetLevel(newLevel);
                await _world.BroadcastInZoneAsync(target.Space,
                    new SUserLevelupPacket { GameId = target.GameId, Level = target.Level }.Encode(),
                    excludeGameId: null, ct);
                await target.SendPacketAsync(target.BuildStatUpdatePacket().Encode(), ct);
                await _worldHandlers.SendSkillListAsync(target, ct);
                return $"Set level to {target.Level} and refreshed class skills.";
            }

            case "give" when parts.Length >= 2 && uint.TryParse(parts[1], out uint giveItemId):
            {
                uint amount = parts.Length >= 3 && uint.TryParse(parts[2], out uint parsedAmt) ? Math.Clamp(parsedAmt, 1, 9999) : 1;
                if (_inventoryHandlers is null)
                    return "Inventory system unavailable.";
                return await _inventoryHandlers.GiveItemAsync(target, giveItemId, amount, ct)
                    ? $"Added item #{giveItemId} x{amount} to {target.ActiveCharacter.Name}'s inventory."
                    : "The item could not be added to the inventory.";
            }

            case "gold" when parts.Length >= 2 && long.TryParse(parts[1], out long goldDelta):
            {
                target.AddMoney(goldDelta);
                if (_inventoryHandlers is not null)
                    await _inventoryHandlers.SendInventoryAsync(target, ct);
                return $"Updated gold by {goldDelta:+#;-#;0} (Total: {target.Money}).";
            }

            case "party" when parts.Length >= 2:
            {
                if (_socialHandlers is null)
                    return "Social system unavailable.";
                return await _socialHandlers.InviteToPartyAsync(target, parts[1], ct);
            }

            case "movie" when parts.Length >= 2 && uint.TryParse(parts[1], out uint movieId):
                await target.SendPacketAsync(new SPlayMoviePacket { Movie = movieId }.Encode(), ct);
                return $"Playing cinematic movie #{movieId}.";

            case "mount":
            {
                uint mountId = parts.Length >= 2 && uint.TryParse(parts[1], out uint mId) ? mId : (target.MountId == 0 ? 1u : 0u);
                await _worldHandlers.MountAsync(target, mountId, ct);
                return mountId == 0 ? "Unmounted." : $"Mounted vehicle #{mountId} (+130 Run Speed).";
            }

            case "dress":
                return await _worldHandlers.OpenDressingRoomAsync(target, ct)
                    ? "Requested the Dressing Room."
                    : "The Dressing Room requires a living character.";

            case "tikat":
                return await _worldHandlers.OpenNativeShopAsync(target, ct)
                    ? "Sent the native store contract and empty catalog for client verification."
                    : "The native store requires a living character.";

            case "campfire":
                await _worldHandlers.SpawnCampfireAsync(target, ct);
                return "Spawned campfire and restored HP/MP.";

            case "buff" when parts.Length >= 2 && uint.TryParse(parts[1], out uint buffId):
            {
                long? durOverrideMs = parts.Length >= 3 && int.TryParse(parts[2], out int secs) ? Math.Clamp(secs, 1, 600) * 1000L : null;
                await _worldHandlers.ApplyAbnormalityByIdAsync(target, buffId, ct, durOverrideMs);
                return durOverrideMs is { } ms
                    ? $"Applied abnormality #{buffId} for {ms / 1000}s."
                    : $"Applied abnormality #{buffId}.";
            }

            default:
                return "Commands: !pos, !velika, !highwatch, !lumbertown, !stepstone, !unstuck, !tp, !spawn, !npcs, !heal, !level, !give, !gold, !party, !movie, !mount [id], !dress, !tikat, !campfire, !buff <id> [s], !players, !broadcast";
        }
    }
}
