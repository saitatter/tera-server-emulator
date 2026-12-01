// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.DataCenter;

public sealed record PlayerSkillInfo(
    uint TemplateId,
    uint SkillId,
    int CooldownMs = 0,
    int MaxStacks = 1,
    int MpCost = 0,
    uint RedirectSkillId = 0,
    int InvincibleMs = 0,
    bool IsNonDamaging = false,
    int[]? StageDurationsMs = null,
    int HitDelayMs = 0,
    float AttackRange = 0f,
    float AttackAngle = 360f,
    float OffsetDistance = 0f);
