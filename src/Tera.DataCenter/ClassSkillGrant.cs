// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.DataCenter;

public sealed record ClassSkillGrant(
    int RequiredLevel,
    uint SkillId,
    bool IsActive);

public sealed record ItemUseInfo(
    int TemplateId,
    string Name,
    string Category,
    string CombatItemType,
    int LinkSkillId,
    uint VehicleId);
