// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;

namespace Tera.Server;

/// <summary>
/// Persists in-world character location, progression, and logout snapshots
/// on behalf of a <see cref="ClientSession"/> without coupling SQLite writes to transport logic.
/// </summary>
internal sealed class CharacterPersistence(ICharacterStore characters, PlayerState player)
{
    public bool TryPersistLocationIfMoved(SessionPhase phase, long nowMs, long minIntervalMs = 10_000)
    {
        if (player.ActiveCharacter is not { } character || phase != SessionPhase.InWorld)
            return false;
        if (nowMs - player.LastLocationSaveMs < minIntervalMs)
            return false;

        bool changed = player.CurrentZoneId != player.LastSavedZoneId
            || float.IsNaN(player.LastSavedX)
            || MathF.Abs(player.X - player.LastSavedX) > 25f
            || MathF.Abs(player.Y - player.LastSavedY) > 25f
            || MathF.Abs(player.Z - player.LastSavedZ) > 25f;
        if (!changed)
            return false;

        characters.UpdateLocation(character.Id, player.CurrentZoneId, player.X, player.Y, player.Z, player.Heading);
        player.LastSavedZoneId = player.CurrentZoneId;
        player.LastSavedX = player.X;
        player.LastSavedY = player.Y;
        player.LastSavedZ = player.Z;
        player.LastLocationSaveMs = nowMs;
        return true;
    }

    public bool AddExp(long gainedExp, out int levelsGained)
    {
        var state = player.CalculateReward(gainedExp, 0, out levelsGained);
        SaveProgression(state);
        return levelsGained > 0;
    }

    public void SetLevel(int newLevel)
    {
        int level = Math.Clamp(newLevel, 1, 70);
        SaveProgression(new CharacterProgression(level, 0, player.ClassStats.MaxHpAt(level), player.ClassStats.MaxMpAt(level), player.Money));
    }

    public void AddMoney(long delta) => SaveProgression(player.CalculateReward(0, delta, out _));

    public void PersistProgression() =>
        SaveProgression(new CharacterProgression(player.Level, player.Exp, player.CurrentHp, player.CurrentMp, player.Money));

    public void SaveWorldState(CharacterRecord character)
    {
        var progression = new CharacterProgression(player.Level, player.Exp, player.CurrentHp, player.CurrentMp, player.Money);
        characters.SaveWorldState(character.Id, player.CurrentZoneId, player.X, player.Y, player.Z, player.Heading, progression);
    }

    private void SaveProgression(CharacterProgression state)
    {
        if (player.ActiveCharacter is { } character)
            characters.UpdateProgression(character.Id, state.Level, state.Exp, state.Hp, state.Mp, state.Money);

        player.ApplyProgression(state);
    }
}
