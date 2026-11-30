// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Protocol;

/// <summary>
/// Bidirectional map between TERA packet names (e.g. "C_CHECK_VERSION") and numeric opcodes.
/// Supports loading standard protocol.*.map files ("NAME = 12345" or "NAME 12345").
/// </summary>
public sealed class OpcodeMap
{
    public const ushort DefaultCCheckVersion = 19900;
    public const ushort DefaultSCheckVersion = 19901;

    private readonly Dictionary<string, ushort> _nameToCode = new(StringComparer.Ordinal);
    private readonly Dictionary<ushort, string> _codeToName = new();

    public int Count => _nameToCode.Count;

    public static OpcodeMap CreateDefault() => CreateGf11502();

    /// <summary>
    /// Built-in opcode map for the final Gameforge EU PC build (115.02 x64),
    /// populated from the generated OpcodeRegistry (2,156 opcodes).
    /// </summary>
    public static OpcodeMap CreateGf11502()
    {
        var map = new OpcodeMap();
        OpcodeRegistry.PopulateGf11502(map);
        return map;
    }

    public static OpcodeMap LoadFromFile(string path)
    {
        var map = CreateDefault();
        foreach (string rawLine in File.ReadLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                continue;

            int commentIdx = line.IndexOf('#');
            if (commentIdx >= 0)
                line = line[..commentIdx].Trim();

            string[] parts = line.Split(['=', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;

            if (ushort.TryParse(parts[1], out ushort code))
            {
                map.Register(parts[0], code);
            }
        }
        return map;
    }

    public void Register(string name, ushort opcode)
    {
        _nameToCode[name] = opcode;
        _codeToName[opcode] = name;
    }

    public bool TryGetOpcode(string name, out ushort opcode) => _nameToCode.TryGetValue(name, out opcode);

    public bool TryGetName(ushort opcode, out string? name) => _codeToName.TryGetValue(opcode, out name);

    public string GetNameOrHex(ushort opcode) =>
        _codeToName.TryGetValue(opcode, out string? name) ? name : $"0x{opcode:X4} ({opcode})";
}
