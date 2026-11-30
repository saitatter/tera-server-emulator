// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.DataCenter;

public readonly record struct DcAddress(ushort SegmentIndex, ushort ElementIndex);

public readonly record struct DcAttribute(ushort NameIndex, ushort TypeCode, uint RawValue, DcAddress StringAddress);

public readonly record struct DcElement(
    ushort NameIndex,
    ushort Unknown1,
    ushort AttributeCount,
    ushort ChildCount,
    DcAddress AttributesAddress,
    DcAddress ChildrenAddress);

/// <summary>
/// Parsed in-memory representation of an unpacked x64 TERA DataCenter v6 binary image.
/// Provides fast lookup of sheets, elements, attributes, and interned UTF-16 strings/names.
/// </summary>
public sealed class DataCenterDocument
{
    public uint Version { get; }
    public DcAttribute[][] AttributeSegments { get; }
    public DcElement[][] ElementSegments { get; }
    public string[] StringSegments { get; }
    public string[] NameSegments { get; }
    public DcAddress[] NameAddresses { get; }

    public DataCenterDocument(
        uint version,
        DcAttribute[][] attributeSegments,
        DcElement[][] elementSegments,
        string[] stringSegments,
        string[] nameSegments,
        DcAddress[] nameAddresses)
    {
        Version = version;
        AttributeSegments = attributeSegments;
        ElementSegments = elementSegments;
        StringSegments = stringSegments;
        NameSegments = nameSegments;
        NameAddresses = nameAddresses;
    }

    public DcElement Root => ElementSegments[0][0];

    public string GetName(ushort nameIndex)
    {
        if (nameIndex == 0 || nameIndex - 1 >= NameAddresses.Length)
            return string.Empty;

        var addr = NameAddresses[nameIndex - 1];
        return ReadNullTerminated(NameSegments, addr);
    }

    public string GetString(DcAddress address) => ReadNullTerminated(StringSegments, address);

    public IEnumerable<DcElement> GetChildren(DcElement parent)
    {
        if (parent.ChildCount == 0) yield break;
        var seg = ElementSegments[parent.ChildrenAddress.SegmentIndex];
        int start = parent.ChildrenAddress.ElementIndex;
        for (int i = 0; i < parent.ChildCount; i++)
        {
            yield return seg[start + i];
        }
    }

    public IEnumerable<(string Name, object Value)> GetAttributes(DcElement element)
    {
        if (element.AttributeCount == 0) yield break;
        var seg = AttributeSegments[element.AttributesAddress.SegmentIndex];
        int start = element.AttributesAddress.ElementIndex;
        for (int i = 0; i < element.AttributeCount; i++)
        {
            var attr = seg[start + i];
            string name = GetName(attr.NameIndex);
            object val = attr.TypeCode switch
            {
                1 => attr.RawValue,
                2 => BitConverter.UInt32BitsToSingle(attr.RawValue),
                5 => attr.RawValue != 0,
                _ => GetString(attr.StringAddress)
            };
            yield return (name, val);
        }
    }

    /// <summary>
    /// Returns all top-level sheet names (e.g. "SkillData", "ItemData", "NpcData") in the DataCenter.
    /// </summary>
    public IReadOnlyList<string> GetSheetNames() =>
        GetChildren(Root).Select(e => GetName(e.NameIndex)).Distinct(StringComparer.Ordinal).OrderBy(x => x).ToList();

    public IEnumerable<DcElement> GetSheets(string sheetName) =>
        GetChildren(Root).Where(e => string.Equals(GetName(e.NameIndex), sheetName, StringComparison.Ordinal));

    private static string ReadNullTerminated(string[] segments, DcAddress addr)
    {
        if (addr.SegmentIndex >= segments.Length) return string.Empty;
        string seg = segments[addr.SegmentIndex];
        if (addr.ElementIndex >= seg.Length) return string.Empty;
        int end = seg.IndexOf('\0', addr.ElementIndex);
        return end < 0 ? seg[addr.ElementIndex..] : seg[addr.ElementIndex..end];
    }
}
