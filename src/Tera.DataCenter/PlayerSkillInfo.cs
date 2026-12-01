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
    float OffsetDistance = 0f)
{
    public SkillImpact[] Impacts { get; init; } = [];
    public ProjectileSpec? Projectile { get; init; }
    public int CooldownGroup { get; init; }
    public int SharedCooldownMs { get; init; }
    public float DamageMultiplier { get; init; } = 1f;
    public int CriticalChanceBasisPoints { get; init; } = 2500;
    public bool HitOnRelease { get; init; }
    public bool MovesCaster { get; init; }
}

public sealed record SkillImpact(int DelayMs, SkillArea[] Areas, float DamageMultiplier = 1f);

public readonly record struct SkillArea(float Radius, float Angle = 360f, float Offset = 0f, int MaxTargets = 0)
{
    public bool Contains(float x, float y, float z, short heading, float targetX, float targetY, float targetZ)
    {
        float headingRad = heading * (MathF.PI / 32768f);
        float dx = targetX - x - MathF.Cos(headingRad) * Offset;
        float dy = targetY - y - MathF.Sin(headingRad) * Offset;
        float dz = targetZ - z;
        if (dx * dx + dy * dy + dz * dz > Radius * Radius)
            return false;
        if (Angle >= 360f || dx * dx + dy * dy < 0.0001f)
            return true;
        float direction = MathF.Atan2(dy, dx) - headingRad;
        float delta = MathF.Abs(MathF.Atan2(MathF.Sin(direction), MathF.Cos(direction)));
        return delta <= Angle * (MathF.PI / 360f);
    }
}

public sealed record ProjectileSpec(float Speed, float Range, float Radius, int LaunchDelayMs = 0, uint VisualSkillId = 0);
