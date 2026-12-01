// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Tera.DataCenter;

namespace Tera.Server;

public sealed record LootEntry(uint ItemId, int MinAmount, int MaxAmount, int ChanceBasisPoints = 10_000);

public sealed record NpcBehavior(float AggroRange = 0, float AttackRange = 180, float LeashRange = 1400,
    int RespawnMs = 15_000, NpcAttackChoice[]? Attacks = null);

public sealed record NpcAttackChoice(int SkillId, float MaxRange, int MaxHpPercent = 100, int CooldownMs = 2000);

public sealed record NpcGameplayRule(QuestNpc Npc, NpcBehavior? Behavior = null, LootEntry[]? Loot = null);

public sealed record VendorOffer(uint ItemId, long BuyPrice = 0, long SellPrice = 0);

public sealed record VendorRule(QuestNpc Npc, VendorOffer[] Offers);

public sealed record RecipeRule(int Id, QuestItemAmount[] Materials, QuestItemAmount Output, int MinimumLevel = 1);

public sealed record ReviveRule(int ZoneId, QuestPosition Destination);

public sealed record UpgradeRule(uint ItemId, uint MaterialId, int MaterialAmount, long Cost, uint MaximumLevel);

public sealed record CompanionRule(uint ItemId, QuestNpc Template);

public sealed record GatheringRule(int Id, int TemplateId, QuestPosition Position, QuestItemAmount Reward, int RespawnMs = 30_000);

public sealed record NavigationBlocker(int ZoneId, float MinX, float MinY, float MaxX, float MaxY);

public sealed record GameplayRules
{
    public static GameplayRules Default { get; } = new();

    public Dictionary<int, long> RequiredExperience { get; init; } = [];
    public NpcGameplayRule[] Npcs { get; init; } = [];
    public VendorRule[] Vendors { get; init; } = [];
    public RecipeRule[] Recipes { get; init; } = [];
    public ReviveRule[] ReviveLocations { get; init; } = [];
    public UpgradeRule[] Upgrades { get; init; } = [];
    public CompanionRule[] Companions { get; init; } = [];
    public GatheringRule[] GatheringNodes { get; init; } = [];
    public NavigationBlocker[] NavigationBlockers { get; init; } = [];
    public bool PrivateLoot { get; init; } = true;
    public int LootReservationMs { get; init; }
    public float PartyCreditRange { get; init; }

    public static GameplayRules Load(string path)
    {
        using var file = File.OpenRead(path);
        return JsonSerializer.Deserialize<GameplayRules>(file, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("Gameplay rules must contain a JSON object.");
    }

    public NpcGameplayRule? FindNpc(int huntingZoneId, int templateId)
    {
        var npc = new QuestNpc(huntingZoneId, templateId);
        return Array.Find(Npcs, rule => rule.Npc == npc);
    }
}
