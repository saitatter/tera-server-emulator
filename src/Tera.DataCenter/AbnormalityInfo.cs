// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.DataCenter;

/// <summary>
/// Normalized Abnormality (buff/debuff) metadata extracted from DataCenter Abnormality sheets.
/// </summary>
public sealed record AbnormalityInfo(
    uint Id,
    long DurationMs,
    bool IsBuff,
    short SpeedBonus = 0,
    int PowerBonus = 0,
    int EnduranceBonus = 0,
    int PeriodicHpDelta = 0,
    int TickIntervalMs = 0);
