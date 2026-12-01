// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.DataCenter;

public sealed record AchievementTemplate(int Id, string Classes, int QuestId)
{
    public QuestRewardItem[] RewardItems { get; init; } = [];
    private static readonly string[] ClassNames =
    [
        "Warrior", "Lancer", "Slayer", "Berserker", "Sorcerer", "Archer", "Priest",
        "Elementalist", "Soulless", "Engineer", "Fighter", "Assassin", "Glaiver"
    ];

    public bool EligibleForClass(int characterClass) =>
        string.IsNullOrEmpty(Classes) || Classes.Equals("common", StringComparison.OrdinalIgnoreCase)
        || (uint)characterClass < ClassNames.Length
        && Classes.Split([',', '|'], StringSplitOptions.TrimEntries).Contains(ClassNames[characterClass], StringComparer.OrdinalIgnoreCase);
}
