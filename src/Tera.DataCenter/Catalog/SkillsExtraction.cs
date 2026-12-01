// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;

namespace Tera.DataCenter;

public sealed partial class GameDataCatalog
{
    private static bool TryReadNpcAttackSkill(DataCenterDocument doc, DcElement skill, int skillId, out NpcAttackSkillInfo info)
    {
        info = default!;
        string type = GetStringAttr(doc, skill, "type");
        if (type is not ("normal" or "movingSkill" or "dash" or "combo" or "combo_instance"))
            return false;

        string atkStr = GetStringAttr(doc, skill, "totalAtk");
        if (float.TryParse(atkStr, CultureInfo.InvariantCulture, out float atk) && atk <= 0f)
            return false;

        var action = doc.GetChildren(skill).FirstOrDefault(e => doc.GetName(e.NameIndex) == "Action");
        if (action.NameIndex == 0)
            return false;

        float timeRate = GetFloatAttr(doc, skill, "timeRate", 1.0f);
        if (timeRate <= 0.1f || !float.IsFinite(timeRate))
            timeRate = 1.0f;

        int[]? stageDurations = ReadStageDurations(doc, action, timeRate);
        if (stageDurations is null || stageDurations.Length == 0)
            return false;

        int totalDuration = Math.Clamp(stageDurations.Sum(), 700, 4500);
        var impacts = ReadSkillImpacts(doc, skill, timeRate);
        int hitDelayMs = impacts.FirstOrDefault()?.DelayMs ?? 0;
        float authoredRange = GetFloatAttr(doc, skill, "attackRange", 0f);
        if (authoredRange <= 0f)
            float.TryParse(GetStringAttr(doc, skill, "attackRange"), CultureInfo.InvariantCulture, out authoredRange);
        float areaRange = impacts.SelectMany(impact => impact.Areas)
            .Select(area => area.Radius + area.Offset).DefaultIfEmpty().Max();
        float range = authoredRange > 0f && float.IsFinite(authoredRange) ? authoredRange : 130f;
        if (areaRange > 0f)
            range = Math.Min(range, areaRange);
        range = Math.Clamp(range, 1f, 10_000f);
        int effectiveHitDelay = hitDelayMs > 0
            ? Math.Clamp(hitDelayMs, 250, Math.Max(300, totalDuration - 100))
            : Math.Clamp(totalDuration * 55 / 100, 350, Math.Max(400, totalDuration - 150));

        if (impacts.Length > 0)
            totalDuration = Math.Max(totalDuration, impacts[^1].DelayMs + 80);
        info = new NpcAttackSkillInfo(skillId, totalDuration, effectiveHitDelay, range) { Impacts = impacts };
        return true;
    }

    private static int[]? ReadStageDurations(DataCenterDocument doc, DcElement action, float timeRate)
    {
        var stageList = doc.GetChildren(action).FirstOrDefault(e => doc.GetName(e.NameIndex) == "StageList");
        if (stageList.NameIndex == 0)
            return null;

        var durations = new List<int>();
        foreach (var stage in doc.GetChildren(stageList))
        {
            if (doc.GetName(stage.NameIndex) != "Stage")
                continue;
            int maxReadOnly = 0;
            int sumExplicit = 0;
            foreach (var seq in doc.GetChildren(stage))
            {
                if (doc.GetName(seq.NameIndex) != "AnimSeq")
                    continue;
                int explicitDur = GetIntAttr(doc, seq, "duration");
                if (explicitDur > 0)
                    sumExplicit += explicitDur;
                float ro = GetFloatAttr(doc, seq, "readOnlyDuration", 0f);
                if (ro <= 0f && float.TryParse(GetStringAttr(doc, seq, "readOnlyDuration"), CultureInfo.InvariantCulture, out float parsedRo))
                    ro = parsedRo;
                if (ro > maxReadOnly)
                    maxReadOnly = (int)MathF.Round(ro);
            }
            int rawMs = sumExplicit > 0 ? sumExplicit : maxReadOnly;
            int scaledMs = rawMs > 0 ? Math.Clamp((int)MathF.Round(rawMs / timeRate), 250, 4000) : 650;
            durations.Add(scaledMs);
        }
        return durations.Count > 0 ? durations.ToArray() : null;
    }

    private static SkillImpact[] ReadSkillImpacts(DataCenterDocument doc, DcElement skill, float timeRate)
    {
        DcElement Child(DcElement parent, string name) =>
            doc.GetChildren(parent).FirstOrDefault(element => doc.GetName(element.NameIndex) == name);

        var timings = new SortedDictionary<int, List<SkillArea>>();
        foreach (var targeting in doc.GetChildren(Child(skill, "TargetingList")))
        {
            if (doc.GetName(targeting.NameIndex) != "Targeting")
                continue;
            int delay = Math.Clamp((int)MathF.Round(GetIntAttr(doc, targeting, "time") / timeRate), 0, 30_000);
            foreach (var area in doc.GetChildren(Child(targeting, "AreaList")))
            {
                if (doc.GetName(area.NameIndex) != "Area")
                    continue;
                float radius = GetFloatAttr(doc, area, "maxRadius", 0f);
                if (!float.IsFinite(radius) || radius <= 0f || radius > 10_000f)
                    continue;
                float angle = GetFloatAttr(doc, area, "rangeAngle", 360f);
                float offset = GetFloatAttr(doc, area, "offsetDistance", 0f);
                int maxTargets = Math.Clamp(GetIntAttr(doc, area, "maxCount"), 0, 64);
                if (!timings.TryGetValue(delay, out var areas))
                    timings.Add(delay, areas = []);
                areas.Add(new SkillArea(radius, angle is > 0f and <= 360f ? angle : 360f,
                    float.IsFinite(offset) ? Math.Clamp(offset, -10_000f, 10_000f) : 0f, maxTargets));
            }
        }

        return timings.Select(pair => new SkillImpact(pair.Key, pair.Value.Distinct().ToArray())).ToArray();
    }

    private static PlayerSkillInfo ReadPlayerSkill(DataCenterDocument doc, DcElement skill, uint templateId, uint skillId)
    {
        DcElement Child(DcElement parent, string name) =>
            doc.GetChildren(parent).FirstOrDefault(element => doc.GetName(element.NameIndex) == name);

        var condition = Child(skill, "Precondition");
        var action = Child(skill, "Action");
        var invincibility = Child(action, "MoveInvincible");
        int invincibleMs = GetIntAttr(doc, invincibility, "startTime") == 0
            ? Math.Clamp(GetIntAttr(doc, invincibility, "endTime"), 0, 30_000) : 0;
        string type = GetStringAttr(doc, skill, "type");
        uint redirect = type == "change" ? (uint)Math.Max(0, GetIntAttr(doc, Child(skill, "ConnectSkill"), "redirectSkill")) : 0;
        bool isNonDamaging = (type is "counter" or "evade")
            && float.TryParse(GetStringAttr(doc, skill, "totalAtk"), CultureInfo.InvariantCulture, out float attack)
            && attack == 0f;

        float timeRate = GetFloatAttr(doc, skill, "timeRate", 1.0f);
        if (timeRate <= 0.05f || !float.IsFinite(timeRate))
            timeRate = 1.0f;
        int[]? stageDurations = ReadStageDurations(doc, action, timeRate);
        var impacts = ReadSkillImpacts(doc, skill, timeRate);
        var largestArea = impacts.SelectMany(impact => impact.Areas).OrderByDescending(area => area.Radius).FirstOrDefault();
        int hitDelayMs = impacts.FirstOrDefault()?.DelayMs ?? 0;
        float areaRange = largestArea.Radius;
        if (areaRange <= 0f)
        {
            float fallbackRange = GetFloatAttr(doc, skill, "attackRange", 0f);
            if (fallbackRange <= 0f && float.TryParse(GetStringAttr(doc, skill, "attackRange"), CultureInfo.InvariantCulture, out float pr))
                fallbackRange = pr;
            areaRange = fallbackRange;
        }

        return new PlayerSkillInfo(templateId, skillId,
            Math.Max(0, GetIntAttr(doc, condition, "coolTime")),
            Math.Max(1, GetIntAttr(doc, condition, "maxStack", 1)),
            Math.Max(0, GetIntAttr(doc, Child(condition, "Cost"), "mp")),
            redirect, invincibleMs, isNonDamaging, stageDurations,
            hitDelayMs, areaRange, largestArea.Angle > 0 ? largestArea.Angle : 360f, largestArea.Offset)
        {
            Impacts = impacts,
            HitOnRelease = type is "charge" or "movingCharge",
            MovesCaster = type == "evade",
            Projectile = ReadProjectile(doc, skill, skillId, timeRate)
        };
    }

    // Bullet rows provide timing and the visual skill ID. Their range and collision radius require separate evidence.
    private static readonly Dictionary<int, (float Range, float Radius)> ProjectileGeometryByCategory = new()
    {
        [5001] = (1800f, 45f)
    };

    private static ProjectileSpec? ReadProjectile(DataCenterDocument doc, DcElement skill, uint skillId, float timeRate)
    {
        var bullet = doc.GetChildren(skill).FirstOrDefault(element => doc.GetName(element.NameIndex) == "Bullet");
        float flightMs = GetFloatAttr(doc, bullet, "flyingDuration");
        int visualSkill = GetIntAttr(doc, bullet, "shotSkill");
        if (!(flightMs > 0) || visualSkill <= 0 || (uint)GetIntAttr(doc, bullet, "startSkill") != skillId)
            return null;

        foreach (string token in GetStringAttr(doc, skill, "category").Split(','))
        {
            if (!int.TryParse(token, CultureInfo.InvariantCulture, out int category)
                || !ProjectileGeometryByCategory.TryGetValue(category, out var geometry))
                continue;

            float detachMs = GetFloatAttr(doc, bullet, "detachTime");
            return new ProjectileSpec(geometry.Range * 1000f * timeRate / flightMs, geometry.Range, geometry.Radius,
                Math.Max(0, (int)MathF.Round(detachMs / timeRate)), (uint)visualSkill);
        }
        return null;
    }

    internal static bool TryParseClassId(string className, out int classId)
    {
        classId = className.Trim().ToLowerInvariant() switch
        {
            "warrior" => 0,
            "lancer" => 1,
            "slayer" => 2,
            "berserker" => 3,
            "sorcerer" => 4,
            "archer" => 5,
            "priest" => 6,
            "elementalist" => 7,
            "soulless" => 8,
            "engineer" => 9,
            "fighter" => 10,
            "assassin" => 11,
            "glaiver" => 12,
            _ => -1
        };
        return classId >= 0;
    }

    private void ReadClassSkills(DataCenterDocument doc)
    {
        var byClass = new Dictionary<int, Dictionary<uint, ClassSkillGrant>>();

        void Record(int classId, int requiredLevel, uint skillId, bool isActive)
        {
            if (skillId == 0)
                return;
            if (!byClass.TryGetValue(classId, out var map))
                byClass[classId] = map = new Dictionary<uint, ClassSkillGrant>();
            int lvl = Math.Max(1, requiredLevel);
            if (!map.TryGetValue(skillId, out var existing) || lvl < existing.RequiredLevel)
                map[skillId] = new ClassSkillGrant(lvl, skillId, isActive);
        }

        foreach (var sheet in doc.GetSheets("DefaultSkillSet"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                if (!TryParseClassId(GetStringAttr(doc, elem, "class"), out int classId))
                    continue;
                string raw = GetStringAttr(doc, elem, "activeSkillIdList");
                foreach (string token in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (uint.TryParse(token.Trim(), out uint sid))
                        Record(classId, 1, sid, true);
                }
                string rawPassive = GetStringAttr(doc, elem, "passiveSkillIdList");
                foreach (string token in rawPassive.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (uint.TryParse(token.Trim(), out uint sid))
                        Record(classId, 1, sid, false);
                }
            }
        }

        foreach (var sheet in doc.GetSheets("SkillGetConList"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                if (!TryParseClassId(GetStringAttr(doc, elem, "class"), out int classId))
                    continue;
                int reqLevel = GetIntAttr(doc, elem, "level", 1);
                uint skillId = (uint)GetIntAttr(doc, elem, "skillId");
                bool isActive = GetBoolAttr(doc, elem, "isActive");
                Record(classId, reqLevel, skillId, isActive);
            }
        }

        foreach (var (classId, map) in byClass)
        {
            _classSkills[classId] = map.Values
                .OrderBy(s => s.RequiredLevel)
                .ThenBy(s => s.SkillId)
                .ToList();
        }
    }
}
