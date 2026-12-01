// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;
using Tera.DataCenter;

namespace Tera.Server;

/// <summary>
/// Declarative server-side patch for a specific quest step (grants items, applies abnormalities,
/// or awards bonus XP/gold beyond what is present in the shipped client DataCenter).
/// </summary>
public sealed record QuestStepPatch(
    int QuestId,
    int TaskId,
    QuestItemAmount[]? GrantItems = null,
    uint[]? ApplyAbnormalities = null,
    long BonusExp = 0,
    long BonusGold = 0,
    string? Note = null);

/// <summary>
/// Declarative client/server content patches loaded from config/client_patches.json
/// (or TERA_CLIENT_PATCHES_PATH). Allows customizing quest rewards, buffs, and client
/// discrepancies without modifying source code.
/// </summary>
public sealed record ClientPatches
{
    public static ClientPatches Default { get; } = new()
    {
        // GF 115.02 client DataCenter strips server-only <완료시이상상태적용> from Quest XML.
        // Restore the official +30% speed buff (98270001, 60s) on Quest 59904 Task 2 (Emun).
        QuestStepPatches =
        [
            new QuestStepPatch(
                QuestId: 59904,
                TaskId: 2,
                ApplyAbnormalities: [98270001u],
                Note: "Restore official Stepstone Isle speed buff (98270001) on Quest 59904 Task 2.")
        ]
    };

    public QuestStepPatch[] QuestStepPatches { get; init; } = [];
    public AbnormalityInfo[] AbnormalityPatches { get; init; } = [];

    public static ClientPatches Load(string path)
    {
        using var file = File.OpenRead(path);
        return JsonSerializer.Deserialize<ClientPatches>(file, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
        }) ?? Default;
    }

    public static ClientPatches LoadOrDefault(string? explicitPath = null)
    {
        string? path = !string.IsNullOrWhiteSpace(explicitPath)
            ? explicitPath
            : File.Exists(Path.Combine("config", "client_patches.json"))
                ? Path.Combine("config", "client_patches.json")
                : null;
        return path is not null ? Load(path) : Default;
    }

    public QuestStepPatch? FindQuestStep(int questId, int taskId) =>
        Array.Find(QuestStepPatches, p => p.QuestId == questId && p.TaskId == taskId);

    public AbnormalityInfo? FindAbnormality(uint id) =>
        Array.Find(AbnormalityPatches, a => a.Id == id);
}
