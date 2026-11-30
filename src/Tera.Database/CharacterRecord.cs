// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

/// <summary>
/// Persisted TERA character record stored in SQLite.
/// </summary>
public sealed record CharacterRecord
{
    public int Id { get; init; }
    public required string AccountName { get; init; }
    public required string Name { get; init; }
    public int Gender { get; init; }
    public int Race { get; init; }
    public int Class { get; init; }
    public required byte[] Appearance { get; init; } // 8 bytes
    public required byte[] Details { get; init; }    // 32 bytes
    public required byte[] Shape { get; init; }      // 64 bytes
    public int Appearance2 { get; init; }
    public int Level { get; init; } = 1;
    public long Exp { get; init; }
    public long Hp { get; init; } = 5000;
    public int Mp { get; init; } = 2000;
    public long Money { get; init; } = 100000;
    public int WorldId { get; init; } = 1;
    public int GuardId { get; init; } = 2;
    public int SectionId { get; init; } = 8;
    public int ZoneId { get; init; } = 5;
    public float X { get; init; } = 16260.0f;
    public float Y { get; init; } = 1253.0f;
    public float Z { get; init; } = -4410.0f;
    public short Heading { get; init; }
    public int LobbySlot { get; init; } = 1;
    public long LastLogoutTime { get; init; }
    public long CreatedAtUnix { get; init; }
}
