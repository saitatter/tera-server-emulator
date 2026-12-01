// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Server;

public sealed record ServerConfig
{
    public string BindAddress { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 7801;
    public string ServerName { get; init; } = "TeraEmu-115.02";
    public string? OpcodeMapPath { get; init; }
    public string DatabasePath { get; init; } = "data/tera.db";
    public string DataCenterPath { get; init; } = Path.Combine("client", "S1Game", "S1Data", "DataCenter_Final_EUR.dat");
    public int MaxCharactersPerAccount { get; init; } = 8;
    public IReadOnlySet<int> SoloZoneIds { get; init; } = new HashSet<int>();
    public GameplayRules Gameplay { get; init; } = GameplayRules.Default;
    public ClientPatches Patches { get; init; } = ClientPatches.Default;
    internal int NpcRespawnDelayMs { get; init; } = 15_000;
}
