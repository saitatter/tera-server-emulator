// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.DataCenter;

/// <summary>
/// Equipment and item combat stats extracted from DataCenter EquipmentData and ItemData.
/// </summary>
public sealed record EquipmentStatsInfo(
    int ItemId,
    int MinAtk,
    int MaxAtk,
    int Defense,
    int Impact,
    int Balance,
    int ItemLevel,
    int CoolTimeSec);
