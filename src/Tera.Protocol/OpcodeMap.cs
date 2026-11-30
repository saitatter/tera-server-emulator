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
    /// Built-in opcode map for the final Gameforge EU PC build (115.02 x64).
    /// </summary>
    public static OpcodeMap CreateGf11502()
    {
        var map = new OpcodeMap();

        // Handshake & Login
        map.Register("C_CHECK_VERSION", DefaultCCheckVersion);
        map.Register("S_CHECK_VERSION", DefaultSCheckVersion);
        map.Register("C_LOGIN_ARBITER", 40075);
        map.Register("S_LOGIN_ACCOUNT_INFO", 56026);
        map.Register("S_LOADING_SCREEN_CONTROL_INFO", 44204);
        map.Register("S_REMAIN_PLAY_TIME", 50996);
        map.Register("S_LOGIN_ARBITER", 43140);
        map.Register("C_SET_VISIBLE_RANGE", 38644);
        map.Register("C_HARDWARE_INFO", 43849);

        // Character Lobby
        map.Register("C_GET_USER_LIST", 49866);
        map.Register("S_GET_USER_LIST", 39197);
        map.Register("C_CAN_CREATE_USER", 41834);
        map.Register("S_CAN_CREATE_USER", 51407);
        map.Register("C_STR_EVALUATE_LIST", 23227);
        map.Register("S_STR_EVALUATE_LIST", 30986);
        map.Register("C_CHECK_USERNAME", 30568);
        map.Register("S_CHECK_USERNAME", 60519);
        map.Register("C_CREATE_USER", 61692);
        map.Register("S_CREATE_USER", 21098);
        map.Register("C_DELETE_USER", 65513);
        map.Register("S_DELETE_USER", 62252);
        map.Register("C_CANCEL_DELETE_USER", 47751);
        map.Register("S_CANCEL_DELETE_USER", 49821);
        map.Register("C_CHANGE_USER_LOBBY_SLOT_ID", 48668);
        map.Register("C_SELECT_USER", 42040);
        map.Register("S_SELECT_USER", 58624);

        // World Entry, Movement, Chat & Lobby Return
        map.Register("S_LOGIN", 37454);
        map.Register("S_LOAD_TOPO", 47256);
        map.Register("C_LOAD_TOPO_PROGRESS", 39341);
        map.Register("S_LOAD_TOPO_PROGRESS", 43511);
        map.Register("C_LOAD_TOPO_FIN", 37250);
        map.Register("S_SPAWN_ME", 64411);
        map.Register("S_CURRENT_CHANNEL", 57159);
        map.Register("S_PLAYER_STAT_UPDATE", 59898);
        map.Register("C_PLAYER_LOCATION", 50765);
        map.Register("S_USER_LOCATION", 42667);
        map.Register("S_SPAWN_USER", 61100);
        map.Register("S_DESPAWN_USER", 32415);
        map.Register("C_CHAT", 55478);
        map.Register("S_CHAT", 41194);
        map.Register("C_REQUEST_GAMESTAT_PING", 30221);
        map.Register("S_RESPONSE_GAMESTAT_PONG", 25608);
        map.Register("C_SIMPLE_TIP_REPEAT_CHECK", 55950);
        map.Register("S_SIMPLE_TIP_REPEAT_CHECK", 55461);
        map.Register("C_VISIT_NEW_SECTION", 39472);
        map.Register("S_VISIT_NEW_SECTION", 41127);
        map.Register("C_RETURN_TO_LOBBY", 61481);
        map.Register("S_PREPARE_RETURN_TO_LOBBY", 38599);
        map.Register("S_RETURN_TO_LOBBY", 56186);
        map.Register("C_CANCEL_RETURN_TO_LOBBY", 62358);
        map.Register("S_CANCEL_RETURN_TO_LOBBY", 64699);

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
