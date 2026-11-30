// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.DataCenter;

public sealed record SkillCooldown(uint TemplateId, uint SkillId, int Milliseconds, int MaxStacks = 1);
