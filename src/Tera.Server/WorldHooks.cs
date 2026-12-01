// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;

namespace Tera.Server;

/// <summary>
/// Declarative cross-module callbacks wired once in <see cref="GameServer"/>
/// so packet handler modules stay decoupled without circular Attach* setters.
/// </summary>
internal sealed class WorldHooks
{
    public Action<ClientSession>? SyncEquippedStats { get; set; }
    public Func<int, CharacterAppearance>? GetAppearance { get; set; }
    public List<Func<ClientSession, CancellationToken, Task>> OnWorldEntered { get; } = [];
    public Func<ClientSession, CancellationToken, Task>? OnWorldQuestsSync { get; set; }
    public Func<ClientSession, uint, CancellationToken, Task<bool>>? OnMovieEnded { get; set; }
    public Func<ClientSession, CancellationToken, Task>? OnPlayerMoved { get; set; }
    public Func<ClientSession, string, CancellationToken, Task<bool>>? TryHandleServiceCommand { get; set; }
    public Func<ClientSession, string, CancellationToken, Task<string>>? ExecuteGmCommand { get; set; }
    public Action<ClientSession>? OnClearTransientState { get; set; }
    public Func<ClientSession, NpcTemplateInfo, bool>? IsNpcVisible { get; set; }
    public Func<ClientSession, Func<SpawnedNpc, bool>>? CreateNpcVisibilityFilter { get; set; }
    public Func<ClientSession, IReadOnlyList<SpawnedNpc>, Dictionary<QuestNpc, short>>? GetNpcQuestMarkers { get; set; }
    public Func<ClientSession, uint, CancellationToken, Task<bool>>? OnQuestItemUsed { get; set; }
    public Func<ClientSession, string, bool>? IsBlockedBy { get; set; }
    public Func<ClientSession, string, CancellationToken, Task<string>>? InviteToParty { get; set; }
    public Func<ClientSession, CancellationToken, Task<bool>>? OpenMerchantContract { get; set; }
    public Func<ClientSession, CancellationToken, Task<bool>>? OpenWarehouseContract { get; set; }
    public Func<ClientSession, CancellationToken, Task<bool>>? OpenEnchantContract { get; set; }
}
