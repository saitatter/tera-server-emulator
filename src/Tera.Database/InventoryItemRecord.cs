// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

/// <summary>
/// Persisted inventory or equipped item record stored in SQLite.
/// Container 0 = Inventory pocket, Container 14 = Equipped profile slots.
/// </summary>
public sealed record InventoryItemRecord
{
    public long DbId { get; init; }
    public int CharacterId { get; init; }
    public uint ItemId { get; init; }
    public uint Container { get; init; }
    public uint Slot { get; init; }
    public uint Amount { get; init; } = 1;
    public uint Enchant { get; init; }
    public bool Soulbound { get; init; }
}
