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

        int[]? stageDurations = ReadStageDurations(doc, action, timeRate, out var stageAnimSeqs);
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
        var firstStageSeqs = stageAnimSeqs.Length > 0 ? stageAnimSeqs[0] : [];
        float rootMotionDistance = stageAnimSeqs.SelectMany(s => s).Sum(s => s.Distance);
        info = new NpcAttackSkillInfo(skillId, totalDuration, effectiveHitDelay, range)
        {
            Impacts = impacts,
            AnimSeqs = firstStageSeqs,
            RootMotionDistance = float.IsFinite(rootMotionDistance) ? Math.Clamp(rootMotionDistance, -800f, 800f) : 0f
        };
        return true;
    }

    private static int[]? ReadStageDurations(DataCenterDocument doc, DcElement action, float timeRate, out SkillAnimSeq[][] stageAnimSeqs)
    {
        stageAnimSeqs = [];
        var stageList = doc.GetChildren(action).FirstOrDefault(e => doc.GetName(e.NameIndex) == "StageList");
        if (stageList.NameIndex == 0)
            return null;

        var durations = new List<int>();
        var animStages = new List<SkillAnimSeq[]>();
        foreach (var stage in doc.GetChildren(stageList))
        {
            if (doc.GetName(stage.NameIndex) != "Stage")
                continue;
            int maxReadOnly = 0;
            int sumExplicit = 0;
            var seqs = new List<SkillAnimSeq>();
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

                int seqMs = explicitDur > 0 ? explicitDur : (int)MathF.Round(ro);
                float xyRate = GetFloatAttr(doc, seq, "rootMotionXYRate", float.NaN);
                if (!float.IsFinite(xyRate))
                    xyRate = GetFloatAttr(doc, seq, "xyRate", 1.0f);
                float zRate = GetFloatAttr(doc, seq, "rootMotionZRate", float.NaN);
                if (!float.IsFinite(zRate))
                    zRate = GetFloatAttr(doc, seq, "zRate", 1.0f);
                float dist = GetFloatAttr(doc, seq, "movingDistance", float.NaN);
                if (!float.IsFinite(dist))
                    dist = GetFloatAttr(doc, seq, "distance", 0f);
                if (seqMs > 0 || MathF.Abs(dist) > 0.01f)
                {
                    seqs.Add(new SkillAnimSeq(
                        (uint)Math.Clamp(seqMs > 0 ? (int)MathF.Round(seqMs / timeRate) : 0, 0, 10_000),
                        float.IsFinite(xyRate) ? xyRate : 1.0f,
                        float.IsFinite(zRate) ? zRate : 1.0f,
                        float.IsFinite(dist) ? Math.Clamp(dist, -1000f, 1000f) : 0f));
                }
            }
            int rawMs = sumExplicit > 0 ? sumExplicit : maxReadOnly;
            int scaledMs = rawMs > 0 ? Math.Clamp((int)MathF.Round(rawMs / timeRate), 250, 4000) : 650;
            durations.Add(scaledMs);
            animStages.Add(seqs.ToArray());
        }
        stageAnimSeqs = animStages.ToArray();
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
        int[]? stageDurations = ReadStageDurations(doc, action, timeRate, out var stageAnimSeqs);
        float rootMotionDistance = stageAnimSeqs.SelectMany(s => s).Sum(s => s.Distance);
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

        float physicalFactor = GetFloatAttr(doc, skill, "physicalFactor", 1f);
        if (!float.IsFinite(physicalFactor) || physicalFactor < 0f)
            physicalFactor = 1f;
        float magicalFactor = GetFloatAttr(doc, skill, "magicalFactor", 1f);
        if (!float.IsFinite(magicalFactor) || magicalFactor < 0f)
            magicalFactor = 1f;
        uint nextSkillId = (uint)Math.Max(0, GetIntAttr(doc, skill, "nextSkill"));

        return new PlayerSkillInfo(templateId, skillId,
            Math.Max(0, GetIntAttr(doc, condition, "coolTime")),
            Math.Max(1, GetIntAttr(doc, condition, "maxStack", 1)),
            Math.Max(0, GetIntAttr(doc, Child(condition, "Cost"), "mp")),
            redirect, invincibleMs, isNonDamaging, stageDurations,
            hitDelayMs, areaRange, largestArea.Angle > 0 ? largestArea.Angle : 360f, largestArea.Offset)
        {
            Impacts = impacts,
            StageAnimSeqs = stageAnimSeqs,
            RootMotionDistance = float.IsFinite(rootMotionDistance) ? Math.Clamp(rootMotionDistance, -800f, 800f) : 0f,
            PhysicalFactor = Math.Clamp(physicalFactor, 0f, 20f),
            MagicalFactor = Math.Clamp(magicalFactor, 0f, 20f),
            NextSkillId = nextSkillId,
            HitOnRelease = type is "charge" or "movingCharge",
            MovesCaster = type == "evade",
            Projectile = ReadProjectile(doc, skill, skillId, timeRate)
        };
    }

    // Bullet rows provide timing and the visual skill ID. 1 meter = 25 world units (18.6m Fireball = 465u).
    private static readonly Dictionary<int, (float Range, float Radius)> ProjectileGeometryByCategory = new()
    {
        [5001] = (465f, 45f)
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

    internal const int CommonClassId = -1;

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

    private static (int Race, int Gender) ParseRaceAndGender(string raceName, string genderName)
    {
        int gender = genderName.Trim().ToLowerInvariant() switch
        {
            "male" => 0,
            "female" => 1,
            _ => -1
        };
        int race = raceName.Trim().ToLowerInvariant() switch
        {
            "human" => 0,
            "highelf" => 1,
            "aman" => 2,
            "castanic" => 3,
            "popori" => 4,
            "baraka" => 5,
            "elin" => 4,
            _ => -1
        };
        if (raceName.Trim().Equals("elin", StringComparison.OrdinalIgnoreCase))
            gender = 1;
        return (race, gender);
    }

    private void ReadClassSkills(DataCenterDocument doc)
    {
        var byClass = new Dictionary<int, Dictionary<(uint SkillId, bool IsActive, int Race, int Gender), ClassSkillGrant>>();

        void Record(int classId, int requiredLevel, uint skillId, bool isActive, int race, int gender)
        {
            if (skillId == 0)
                return;
            if (!byClass.TryGetValue(classId, out var map))
                byClass[classId] = map = new();
            int lvl = Math.Max(1, requiredLevel);
            var key = (skillId, isActive, race, gender);
            if (!map.TryGetValue(key, out var existing) || lvl < existing.RequiredLevel)
                map[key] = new ClassSkillGrant(lvl, skillId, isActive, race, gender);
        }

        foreach (var sheet in doc.GetSheets("DefaultSkillSet"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                string rawClass = GetStringAttr(doc, elem, "class");
                int classId;
                if (rawClass.Trim().Equals("common", StringComparison.OrdinalIgnoreCase))
                    classId = CommonClassId;
                else if (!TryParseClassId(rawClass, out classId))
                    continue;

                var (race, gender) = ParseRaceAndGender(
                    GetStringAttr(doc, elem, "race"),
                    GetStringAttr(doc, elem, "gender"));
                string raw = GetStringAttr(doc, elem, "activeSkillIdList");
                foreach (string token in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (uint.TryParse(token.Trim(), out uint sid))
                        Record(classId, 1, sid, true, race, gender);
                }
                string rawPassive = GetStringAttr(doc, elem, "passiveSkillIdList");
                foreach (string token in rawPassive.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (uint.TryParse(token.Trim(), out uint sid))
                        Record(classId, 1, sid, false, race, gender);
                }
            }
        }

        foreach (var sheet in doc.GetSheets("SkillGetConList"))
        {
            foreach (var elem in doc.GetChildren(sheet))
            {
                string rawClass = GetStringAttr(doc, elem, "class");
                int classId;
                if (rawClass.Trim().Equals("common", StringComparison.OrdinalIgnoreCase))
                    classId = CommonClassId;
                else if (!TryParseClassId(rawClass, out classId))
                    continue;

                var (race, gender) = ParseRaceAndGender(
                    GetStringAttr(doc, elem, "race"),
                    GetStringAttr(doc, elem, "gender"));
                // Only extract race-specific common skills (racial passives/actives); skip the 3,500+
                // generic mount/pet/event skills that have class=Common and race=Common.
                if (classId == CommonClassId && race < 0)
                    continue;
                int reqLevel = GetIntAttr(doc, elem, "level", 1);
                uint skillId = (uint)GetIntAttr(doc, elem, "skillId");
                bool isActive = GetBoolAttr(doc, elem, "isActive");
                Record(classId, reqLevel, skillId, isActive, race, gender);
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
