// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Server.Handlers;

public sealed partial class WorldHandlers
{
    private readonly Dictionary<long, (ClientSession Owner, SpawnedNpc Npc)> _companions = [];

    internal async Task<bool> SetCompanionAsync(ClientSession owner, CompanionRule? rule, CancellationToken ct)
    {
        if (rule is not null && (!_catalog.TryGetNpc(rule.Template.HuntingZoneId, rule.Template.TemplateId, out var template)
            || template is not { IsVillager: true, ShapeId: > 0 }))
            return false;

        await _npcUpdates.WaitAsync(ct);
        try
        {
            if (_companions.Remove(owner.SessionId, out var previous))
            {
                _spatial.RemoveNpc(previous.Npc);
                await RefreshZoneNpcsAsync(previous.Npc.Space, ct);
            }
            if (rule is not null && _catalog.TryGetNpc(rule.Template.HuntingZoneId, rule.Template.TemplateId, out var body)
                && body is not null)
            {
                var npc = _spatial.AddNpc(owner.Space, body, owner.X - 80f, owner.Y, owner.Z, owner.Heading);
                npc.IsCompanion = true;
                _companions[owner.SessionId] = (owner, npc);
                await RefreshZoneNpcsAsync(owner.Space, ct);
            }
            return true;
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    private async Task UpdateCompanionsAsync(HashSet<WorldSpace> changed, CancellationToken ct)
    {
        foreach (var (owner, npc) in _companions.Values)
        {
            if (owner.Phase == SessionPhase.InWorld && owner.Space == npc.Space
                && await MoveNpcAsync(npc, owner.X, owner.Y, owner.Z, stopRange: 95f, ct, speed: 220))
                changed.Add(npc.Space);
        }
    }
}
