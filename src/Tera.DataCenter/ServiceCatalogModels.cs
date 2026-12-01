// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.DataCenter;

[Flags]
public enum VillagerServiceKind
{
    None = 0,
    Merchant = 1 << 0,
    Banker = 1 << 1,
    Parcel = 1 << 2,
    Broker = 1 << 3,
    FlightMaster = 1 << 4,
    Teleportal = 1 << 5,
    SkillTrainer = 1 << 6,
    GuildManager = 1 << 7,
    CrystalMerchant = 1 << 8,
    SpecialtyStore = 1 << 9
}

public sealed record VillagerServiceInfo(
    int HuntingZoneId,
    int TemplateId,
    VillagerServiceKind Services,
    string Title);

public sealed record CrestTemplateInfo(
    int Id,
    int CharacterClass,
    int RequiredLevel,
    int CostPoints,
    int PassivityId);

public sealed record PassivityInfo(
    int Id,
    int Type,
    int Method,
    float Value,
    int Condition);

public sealed record PegasusRouteInfo(
    int DestinationRegionId,
    int PegasusId,
    int PathId,
    int ContinentId);

public sealed record CraftingRecipeInfo(
    int Id,
    int CategoryId,
    uint ResultItemId,
    uint ResultCount,
    uint CriticalItemId,
    uint CriticalCount,
    int RequiredSkillId,
    int RequiredProficiency,
    QuestItemAmount[] Materials);

public sealed record EnchantProfileInfo(
    int Id,
    float AttackRate,
    float DefenseRate,
    float ImpactRate,
    float BalanceRate);

public sealed record InventoryExpansionTier(int Step, long GoldCost);

public sealed record SkillPolishingInfo(
    int Id,
    int CharacterClass,
    int RequiredLevel,
    int RequiredSkillId,
    int EffectDataId,
    long GoldCost,
    int SpCost);
