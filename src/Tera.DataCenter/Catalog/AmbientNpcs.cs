// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Numerics;

namespace Tera.DataCenter;

public sealed partial class GameDataCatalog
{
    private void ReadAmbientNpcPlacements(DataCenterDocument document)
    {
        var anchors = _spawnsByContinent.Values.SelectMany(spawns => spawns).ToLookup(spawn => spawn.HuntingZoneId);
        foreach (var sheet in document.GetSheets("TerritoryData"))
        {
            int huntingZone = GetIntAttr(document, sheet, "huntingZoneId");
            foreach (var group in document.GetChildren(sheet))
            foreach (var list in document.GetChildren(group))
            foreach (var territory in document.GetChildren(list))
            {
                if (document.GetName(territory.NameIndex) != "Territory"
                    || GetIntAttr(document, territory, "absoluteFenceZ") != 0)
                    continue;

                var children = document.GetChildren(territory).ToArray();
                var placed = children.Where(child => document.GetName(child.NameIndex) == "Npc"
                        && !GetBoolAttr(document, child, "conditionalSpawn"))
                    .Select(child => (Template: GetIntAttr(document, child, "npcTemplateId"), Heading: GetIntAttr(document, child, "dir")))
                    .Where(npc => _npcs.TryGetValue((huntingZone, npc.Template), out var template)
                        && (IsAmbientCritterTemplate(template)
                            || (IsAmbientVillagerTemplate(template) && !_spawnsByNpc.ContainsKey(new QuestNpc(huntingZone, npc.Template)))))
                    .DistinctBy(npc => npc.Template).ToArray();
                if (placed.Length == 0)
                    continue;

                var fence = children.Where(child => document.GetName(child.NameIndex) == "Fence")
                    .Select(child => ReadPosition(GetStringAttr(document, child, "pos"))).ToArray();
                if (fence.Length != 3 || fence.Any(point => point is null))
                    continue;
                var points = fence.Select(point => point!.Value).ToArray();
                Vector3 center = (points[0] + points[1] + points[2]) / 3;
                if (points.Any(point => Vector3.DistanceSquared(center, point) > 250 * 250))
                    continue;

                var anchor = anchors[huntingZone]
                    .Where(spawn => Vector3.DistanceSquared(center, new(spawn.X, spawn.Y, spawn.Z)) <= 5000 * 5000)
                    .MinBy(spawn => Vector3.DistanceSquared(center, new(spawn.X, spawn.Y, spawn.Z)));
                if (anchor is null)
                    continue;

                int zone = anchor.ContinentId;
                var critterPatrol = points.Select(point => Vector3.Lerp(center, point, 0.6f))
                    .Select(point => new QuestPosition(zone, point.X, point.Y, point.Z)).ToArray();
                foreach (var npc in placed)
                {
                    bool isCritter = _npcs.TryGetValue((huntingZone, npc.Template), out var tmpl) && IsAmbientCritterTemplate(tmpl);
                    short heading = unchecked((short)(npc.Heading * 65536d / 360));
                    AddAmbientNpcPlacement(new(new(zone, huntingZone, npc.Template, center.X, center.Y, center.Z),
                        heading, isCritter ? critterPatrol : []));
                }
            }
        }

        static Vector3? ReadPosition(string text)
        {
            string[] parts = text.Split(',');
            if (parts.Length != 3
                || !float.TryParse(parts[0], CultureInfo.InvariantCulture, out float x)
                || !float.TryParse(parts[1], CultureInfo.InvariantCulture, out float y)
                || !float.TryParse(parts[2], CultureInfo.InvariantCulture, out float z)
                || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                return null;
            return new Vector3(x, y, z);
        }
    }
}
