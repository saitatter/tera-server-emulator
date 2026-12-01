// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Tera.Crypto;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server.Dispatching;

namespace Tera.Server;

/// <summary>
/// Manages a single connected TERA game client: unencrypted 4x128-byte key exchange,
/// encrypted packet framing, session state, and delegation to <see cref="PacketDispatcher"/>.
/// </summary>
public sealed class ClientSession
{
    private static readonly byte[] InitialGreeting = [0x01, 0x00, 0x00, 0x00];
    private static readonly OpcodeMap CanonicalOpcodes = OpcodeMap.CreateDefault();

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly OpcodeMap _opcodes;
    private readonly ICharacterStore _characters;
    private readonly WorldManager _world;
    private readonly PacketDispatcher _dispatcher;
    private readonly Func<ClientSession, CancellationToken, Task> _onCharacterLeaving;
    private readonly SemaphoreSlim _execution = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private TeraSessionCrypto? _crypto;

    public PlayerState Player { get; }
    public long SessionId { get; }
    public ServerConfig Config { get; }
    internal bool IsLoopback => _tcp.Client.RemoteEndPoint is IPEndPoint endpoint && IPAddress.IsLoopback(endpoint.Address);
    public string AccountName { get; private set; } = "dev";
    public SessionPhase Phase { get; private set; } = SessionPhase.Connecting;

    internal int ZoneVisit => Player.ZoneVisit;
    internal (uint ActionId, ulong SkillId)? ActiveSkill { get => Player.ActiveSkill; set => Player.ActiveSkill = value; }
    internal Dictionary<uint, Queue<long>> SkillCooldowns => Player.SkillCooldowns;
    internal long SkillInvincibleUntil { get => Player.SkillInvincibleUntil; set => Player.SkillInvincibleUntil = value; }
    internal (int Type, int Id)? ShopContract { get => Player.ShopContract; set => Player.ShopContract = value; }
    public CharacterRecord? ActiveCharacter => Player.ActiveCharacter;
    public ulong GameId => Player.GameId;
    public uint TemplateId => Player.TemplateId;
    public int CurrentZoneId => Player.CurrentZoneId;
    internal WorldSpace Space => Config.SoloZoneIds.Contains(CurrentZoneId)
        ? new(CurrentZoneId, SessionId, ZoneVisit)
        : new(CurrentZoneId);
    public float X => Player.X;
    public float Y => Player.Y;
    public float Z => Player.Z;
    public short Heading => Player.Heading;
    public int Level => Player.Level;
    public long Exp => Player.Exp;
    public long MaxHp => Player.MaxHp;
    public long CurrentHp => Player.CurrentHp;
    public int MaxMp => Player.MaxMp;
    public int CurrentMp => Player.CurrentMp;
    public long Money => Player.Money;
    public bool Alive => Player.Alive;
    public uint MountId { get => Player.MountId; set => Player.MountId = value; }
    public int BonusAttack { get => Player.BonusAttack; set => Player.BonusAttack = value; }
    public int BonusDefense { get => Player.BonusDefense; set => Player.BonusDefense = value; }
    internal long LastCombatTimeMs => Player.LastCombatTimeMs;
    internal bool InCombatStance { get => Player.InCombatStance; set => Player.InCombatStance = value; }
    internal HashSet<ulong> VisibleNpcIds => Player.VisibleNpcIds;
    internal Dictionary<ulong, short> VisibleQuestMarkers => Player.VisibleQuestMarkers;
    internal float LastAoiX { get => Player.LastAoiX; set => Player.LastAoiX = value; }
    internal float LastAoiY { get => Player.LastAoiY; set => Player.LastAoiY = value; }

    public static long ExpRequiredForLevel(int level) => PlayerState.ExpRequiredForLevel(level);
    internal static bool IsWorldPosition(float x, float y, float z) => PlayerState.IsWorldPosition(x, y, z);

    public ClientSession(
        long sessionId,
        TcpClient tcp,
        OpcodeMap opcodes,
        ServerConfig config,
        ICharacterStore characters,
        WorldManager world,
        PacketDispatcher dispatcher,
        Func<ClientSession, CancellationToken, Task> onCharacterLeaving)
    {
        SessionId = sessionId;
        _tcp = tcp;
        _stream = tcp.GetStream();
        _opcodes = opcodes;
        Config = config;
        Player = new PlayerState(config.Gameplay.RequiredExperience);
        _characters = characters;
        _world = world;
        _dispatcher = dispatcher;
        _onCharacterLeaving = onCharacterLeaving;
    }

    internal static ulong CharacterGameId(int characterId) => 0x00008000_00000000UL | (uint)characterId;

    internal void EnterLobby(string accountName)
    {
        AccountName = accountName;
        Phase = SessionPhase.Lobby;
    }

    internal CharacterRecord? TrySelectCharacter(int characterId)
    {
        ulong gameId = CharacterGameId(characterId);
        if (Phase != SessionPhase.Lobby || !_world.TryReserve(gameId, this))
            return null;

        try
        {
            var character = _characters.GetById(characterId);
            if (character is null || !string.Equals(character.AccountName, AccountName, StringComparison.Ordinal))
                return null;

            AttachCharacter(character, gameId);
            return character;
        }
        finally
        {
            if (Phase == SessionPhase.Lobby)
                _world.Release(gameId, this);
        }
    }

    private void AttachCharacter(CharacterRecord character, ulong gameId)
    {
        Player.AttachCharacter(character, gameId);
        Phase = SessionPhase.LoadingWorld;
    }

    internal void BeginWorldLoad(int zoneId, float x, float y, float z)
    {
        Phase = SessionPhase.LoadingWorld;
        Player.BeginWorldLoad(zoneId, x, y, z);
    }

    internal void CompleteWorldLoad() => Phase = SessionPhase.InWorld;

    public (long NewHp, bool Died) ApplyDamage(long amount) => Player.ApplyDamage(amount);
    public void Heal(long hpAmount, int mpAmount) => Player.Heal(hpAmount, mpAmount);
    public void RestoreFullVitals() => Player.RestoreFullVitals();
    public void MarkCombatActivity() => Player.MarkCombatActivity();
    public bool RegenerateVitals(long nowMs, out long hpDiff, out int mpDiff) => Player.RegenerateVitals(nowMs, out hpDiff, out mpDiff);
    public void ConsumeMp(int amount) => Player.ConsumeMp(amount);
    public bool UpdatePosition(float x, float y, float z, short heading) => Player.UpdatePosition(x, y, z, heading);
    public SPlayerStatUpdatePacket BuildStatUpdatePacket() => Player.BuildStatUpdatePacket();
    internal CharacterProgression CalculateReward(long gainedExp, long moneyDelta, out int levelsGained) =>
        Player.CalculateReward(gainedExp, moneyDelta, out levelsGained);

    public bool TryPersistLocationIfMoved(long nowMs, long minIntervalMs = 10_000)
    {
        if (ActiveCharacter is not { } character || Phase != SessionPhase.InWorld)
            return false;
        if (nowMs - Player.LastLocationSaveMs < minIntervalMs)
            return false;

        bool changed = CurrentZoneId != Player.LastSavedZoneId
            || float.IsNaN(Player.LastSavedX)
            || MathF.Abs(X - Player.LastSavedX) > 25f
            || MathF.Abs(Y - Player.LastSavedY) > 25f
            || MathF.Abs(Z - Player.LastSavedZ) > 25f;
        if (!changed)
            return false;

        _characters.UpdateLocation(character.Id, CurrentZoneId, X, Y, Z, Heading);
        Player.LastSavedZoneId = CurrentZoneId;
        Player.LastSavedX = X;
        Player.LastSavedY = Y;
        Player.LastSavedZ = Z;
        Player.LastLocationSaveMs = nowMs;
        return true;
    }

    public bool AddExp(long gainedExp, out int levelsGained)
    {
        var state = CalculateReward(gainedExp, 0, out levelsGained);
        SaveProgression(state);
        return levelsGained > 0;
    }

    public void SetLevel(int newLevel)
    {
        int level = Math.Clamp(newLevel, 1, 70);
        SaveProgression(new CharacterProgression(level, 0, PlayerState.MaxHpAt(level), PlayerState.MaxMpAt(level), Money));
    }

    public void AddMoney(long delta) => SaveProgression(CalculateReward(0, delta, out _));

    public void PersistProgression() => SaveProgression(new CharacterProgression(Level, Exp, CurrentHp, CurrentMp, Money));

    private void SaveProgression(CharacterProgression state)
    {
        if (ActiveCharacter is { } character)
            _characters.UpdateProgression(character.Id, state.Level, state.Exp, state.Hp, state.Mp, state.Money);

        ApplyPersistedProgression(state);
    }

    internal void ApplyPersistedProgression(CharacterProgression state) => Player.ApplyProgression(state);

    internal async Task SaveAndLeaveWorldAsync()
    {
        if (ActiveCharacter is not { } character)
            return;

        try
        {
            await _world.HideAsync(this, CancellationToken.None);
            var progression = new CharacterProgression(Level, Exp, CurrentHp, CurrentMp, Money);
            _characters.SaveWorldState(character.Id, CurrentZoneId, X, Y, Z, Heading, progression);
        }
        finally
        {
            try
            {
                await _onCharacterLeaving(this, CancellationToken.None);
            }
            finally
            {
                _world.Release(GameId, this);
                Player.Reset();
                Phase = SessionPhase.Lobby;
            }
        }
    }

    internal async Task<T> RunInWorldAsync<T>(int zoneVisit, Func<Task<T>> action, T unavailable, CancellationToken ct)
    {
        await _execution.WaitAsync(ct);
        try
        {
            return Phase == SessionPhase.InWorld && ZoneVisit == zoneVisit ? await action() : unavailable;
        }
        finally
        {
            _execution.Release();
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        string remote = _tcp.Client.RemoteEndPoint?.ToString() ?? "unknown";
        Console.WriteLine($"[Session {SessionId}] Connected from {remote}");

        try
        {
            await PerformHandshakeAsync(ct);
            Console.WriteLine($"[Session {SessionId}] Crypto handshake complete.");

            await PacketLoopAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Server shutting down
        }
        catch (EndOfStreamException)
        {
            Console.WriteLine($"[Session {SessionId}] Client disconnected.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Session {SessionId}] Error: {ex.Message}");
        }
        finally
        {
            _tcp.Dispose();
            await _execution.WaitAsync(CancellationToken.None);
            try
            {
                await SaveAndLeaveWorldAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Session {SessionId}] Failed to leave world: {ex.Message}");
            }
            finally
            {
                _execution.Release();
            }
            Console.WriteLine($"[Session {SessionId}] Closed.");
        }
    }

    public Task SendSystemChatAsync(string text, CancellationToken ct) =>
        SendPacketAsync(
            new SChatPacket(0, 0, "System", $"<FONT>{text}</FONT>", IsGm: true).Encode((ushort)GameOpcode.S_CHAT),
            ct);

    public async Task SendPacketAsync(byte[] packet, CancellationToken ct, bool quiet = false)
    {
        await SendPacketAsync(packet, ct, quiet, isCurrent: null);
    }

    internal async Task<bool> SendPacketAsync(byte[] packet, CancellationToken ct, bool quiet, Func<bool>? isCurrent)
    {
        if (_crypto is null)
            throw new InvalidOperationException("Cannot send encrypted packet before handshake completes.");

        ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(2, 2));
        byte[] wire = (byte[])packet.Clone();
        string name = CanonicalOpcodes.GetNameOrHex(opcode);
        if (_opcodes.TryGetOpcode(name, out ushort wireOpcode))
            BinaryPrimitives.WriteUInt16LittleEndian(wire.AsSpan(2, 2), wireOpcode);

        await _sendLock.WaitAsync(ct);
        try
        {
            if (isCurrent is not null && !isCurrent())
                return false;

            using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            _crypto.Encrypt(wire);
            try
            {
                await _stream.WriteAsync(wire, writeTimeout.Token);
            }
            catch
            {
                // Continuing after a failed encrypted write could desynchronize the cipher.
                _tcp.Dispose();
                throw;
            }
        }
        finally
        {
            _sendLock.Release();
        }

        if (!quiet)
            Console.WriteLine($"[Session {SessionId}] S->C {name} ({packet.Length} bytes)");
        return true;
    }

    private async Task PerformHandshakeAsync(CancellationToken ct)
    {
        await _stream.WriteAsync(InitialGreeting, ct);

        byte[] clientKey1 = new byte[KeyUtils.KeySize];
        byte[] clientKey2 = new byte[KeyUtils.KeySize];
        byte[] serverKey1 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);
        byte[] serverKey2 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);

        await ReadExactAsync(clientKey1, ct);
        await _stream.WriteAsync(serverKey1, ct);
        await ReadExactAsync(clientKey2, ct);
        await _stream.WriteAsync(serverKey2, ct);

        _crypto = TeraSessionCrypto.CreateServer(clientKey1, clientKey2, serverKey1, serverKey2);
    }

    private async Task PacketLoopAsync(CancellationToken ct)
    {
        byte[] header = new byte[PacketReader.HeaderSize];

        while (!ct.IsCancellationRequested)
        {
            await ReadExactAsync(header, ct);
            _crypto!.Decrypt(header);

            ushort length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0, 2));
            ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2, 2));

            if (length < PacketReader.HeaderSize)
                throw new InvalidDataException($"Invalid packet length {length} (opcode 0x{opcode:X4}).");

            byte[] packet = new byte[length];
            Buffer.BlockCopy(header, 0, packet, 0, PacketReader.HeaderSize);

            int bodyLength = length - PacketReader.HeaderSize;
            if (bodyLength > 0)
            {
                await ReadExactAsync(packet.AsMemory(PacketReader.HeaderSize, bodyLength), ct);
                _crypto.Decrypt(packet.AsSpan(PacketReader.HeaderSize, bodyLength));
            }

            await _execution.WaitAsync(ct);
            try
            {
                await _dispatcher.DispatchAsync(this, opcode, packet, ct);
            }
            finally
            {
                _execution.Release();
            }
        }
    }

    private async Task ReadExactAsync(Memory<byte> buffer, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await _stream.ReadAsync(buffer[totalRead..], ct);
            if (read == 0)
                throw new EndOfStreamException();
            totalRead += read;
        }
    }
}
