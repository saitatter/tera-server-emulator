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

    public long SessionId { get; }
    public ServerConfig Config { get; }
    internal bool IsLoopback => _tcp.Client.RemoteEndPoint is IPEndPoint endpoint && IPAddress.IsLoopback(endpoint.Address);
    public string AccountName { get; private set; } = "dev";
    public SessionPhase Phase { get; private set; } = SessionPhase.Connecting;
    internal int ZoneVisit { get; private set; }
    internal (uint ActionId, ulong SkillId)? ActiveSkill { get; set; }
    internal Dictionary<uint, Queue<long>> SkillCooldowns { get; } = [];
    internal long SkillInvincibleUntil { get; set; }
    internal (int Type, int Id)? ShopContract { get; set; }
    public CharacterRecord? ActiveCharacter { get; private set; }
    public ulong GameId { get; private set; }
    public uint TemplateId { get; private set; }
    public int CurrentZoneId { get; private set; }
    public float X { get; private set; }
    public float Y { get; private set; }
    public float Z { get; private set; }
    public short Heading { get; private set; }

    public int Level { get; private set; } = 1;
    public long Exp { get; private set; }
    public long MaxHp => MaxHpAt(Level);
    public long CurrentHp { get; private set; } = 5000;
    public int MaxMp => MaxMpAt(Level);
    public int CurrentMp { get; private set; } = 2000;
    public long Money { get; private set; } = 100000;
    public bool Alive { get; private set; } = true;
    public uint MountId { get; set; }
    public int BonusAttack { get; set; }
    public int BonusDefense { get; set; }
    internal long LastCombatTimeMs { get; private set; }
    internal bool InCombatStance { get; set; }
    internal float LastSavedX { get; set; } = float.NaN;
    internal float LastSavedY { get; set; } = float.NaN;
    internal float LastSavedZ { get; set; } = float.NaN;
    internal int LastSavedZoneId { get; set; }
    internal long LastLocationSaveMs { get; set; }
    internal HashSet<ulong> VisibleNpcIds { get; } = [];
    internal Dictionary<ulong, short> VisibleQuestMarkers { get; } = [];
    internal float LastAoiX { get; set; } = float.NaN;
    internal float LastAoiY { get; set; } = float.NaN;

    public static long ExpRequiredForLevel(int level) =>
        level <= 1 ? 500L : (long)Math.Round(500.0 * Math.Pow(level, 2.2));
    private static long MaxHpAt(int level) => 4500L + level * 500L;
    private static int MaxMpAt(int level) => 1900 + level * 100;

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
        ActiveCharacter = character;
        GameId = gameId;
        TemplateId = TeraTemplateId.Compute(character.Race, character.Gender, character.Class);
        Heading = character.Heading;
        Level = Math.Clamp(character.Level, 1, 70);
        Exp = Math.Max(0, character.Exp);
        CurrentHp = character.Hp > 0 ? Math.Min(character.Hp, MaxHp) : MaxHp;
        CurrentMp = Math.Clamp(character.Mp, 0, MaxMp);
        Money = Math.Max(0, character.Money);
        Alive = CurrentHp > 0;
        BeginWorldLoad(character.ZoneId, character.X, character.Y, character.Z);
    }

    internal void BeginWorldLoad(int zoneId, float x, float y, float z)
    {
        Phase = SessionPhase.LoadingWorld;
        ZoneVisit++;
        ActiveSkill = null;
        SkillInvincibleUntil = 0;
        ShopContract = null;
        CurrentZoneId = zoneId;
        X = x;
        Y = y;
        Z = z;
    }

    internal void CompleteWorldLoad() => Phase = SessionPhase.InWorld;

    public (long NewHp, bool Died) ApplyDamage(long amount)
    {
        if (!Alive || amount <= 0 || Environment.TickCount64 < SkillInvincibleUntil)
            return (CurrentHp, false);

        CurrentHp = Math.Max(0, CurrentHp - amount);
        bool died = CurrentHp == 0;
        if (died)
            Alive = false;
        return (CurrentHp, died);
    }

    public void Heal(long hpAmount, int mpAmount)
    {
        if (!Alive)
            return;
        CurrentHp = Math.Min(MaxHp, CurrentHp + Math.Max(0, hpAmount));
        CurrentMp = Math.Min(MaxMp, CurrentMp + Math.Max(0, mpAmount));
    }

    public void RestoreFullVitals()
    {
        Alive = true;
        CurrentHp = MaxHp;
        CurrentMp = MaxMp;
    }

    public void MarkCombatActivity() => LastCombatTimeMs = Environment.TickCount64;

    public bool TryPersistLocationIfMoved(long nowMs, long minIntervalMs = 10_000)
    {
        if (ActiveCharacter is not { } character || Phase != SessionPhase.InWorld)
            return false;
        if (nowMs - LastLocationSaveMs < minIntervalMs)
            return false;

        bool changed = CurrentZoneId != LastSavedZoneId
            || float.IsNaN(LastSavedX)
            || MathF.Abs(X - LastSavedX) > 25f
            || MathF.Abs(Y - LastSavedY) > 25f
            || MathF.Abs(Z - LastSavedZ) > 25f;
        if (!changed)
            return false;

        _characters.UpdateLocation(character.Id, CurrentZoneId, X, Y, Z, Heading);
        LastSavedZoneId = CurrentZoneId;
        LastSavedX = X;
        LastSavedY = Y;
        LastSavedZ = Z;
        LastLocationSaveMs = nowMs;
        return true;
    }

    public bool RegenerateVitals(long nowMs, out long hpDiff, out int mpDiff)
    {
        hpDiff = 0;
        mpDiff = 0;
        if (!Alive || ActiveCharacter is null)
            return false;

        bool inCombat = nowMs - LastCombatTimeMs < 5_000;
        if (!inCombat && CurrentHp < MaxHp)
        {
            long rate = Math.Max(50L, MaxHp / 20);
            long nextHp = Math.Min(MaxHp, CurrentHp + rate);
            hpDiff = nextHp - CurrentHp;
            CurrentHp = nextHp;
        }

        if (CurrentMp < MaxMp)
        {
            int rate = inCombat ? Math.Max(15, MaxMp / 50) : Math.Max(40, MaxMp / 16);
            int nextMp = Math.Min(MaxMp, CurrentMp + rate);
            mpDiff = nextMp - CurrentMp;
            CurrentMp = nextMp;
        }

        return hpDiff > 0 || mpDiff > 0;
    }

    public void ConsumeMp(int amount)
    {
        CurrentMp = Math.Max(0, CurrentMp - Math.Max(0, amount));
    }

    public bool AddExp(long gainedExp, out int levelsGained)
    {
        var state = CalculateReward(gainedExp, 0, out levelsGained);
        SaveProgression(state);
        return levelsGained > 0;
    }

    internal CharacterProgression CalculateReward(long gainedExp, long moneyDelta, out int levelsGained)
    {
        int level = Level;
        long exp = Exp;
        levelsGained = 0;
        if (gainedExp > 0 && level < 70)
        {
            exp = gainedExp > long.MaxValue - exp ? long.MaxValue : exp + gainedExp;
            while (level < 70 && exp >= ExpRequiredForLevel(level))
            {
                exp -= ExpRequiredForLevel(level);
                level++;
            }

            if (level == 70)
                exp = 0;
            levelsGained = level - Level;
        }
        long money = moneyDelta > long.MaxValue - Money ? long.MaxValue : Math.Max(0, Money + moneyDelta);
        return new CharacterProgression(level, exp, levelsGained > 0 ? MaxHpAt(level) : CurrentHp,
            levelsGained > 0 ? MaxMpAt(level) : CurrentMp, money);
    }

    public void SetLevel(int newLevel)
    {
        int level = Math.Clamp(newLevel, 1, 70);
        SaveProgression(new CharacterProgression(level, 0, MaxHpAt(level), MaxMpAt(level), Money));
    }

    public void AddMoney(long delta) => SaveProgression(CalculateReward(0, delta, out _));

    public void PersistProgression() => SaveProgression(new CharacterProgression(Level, Exp, CurrentHp, CurrentMp, Money));

    private void SaveProgression(CharacterProgression state)
    {
        if (ActiveCharacter is { } character)
            _characters.UpdateProgression(character.Id, state.Level, state.Exp, state.Hp, state.Mp, state.Money);

        ApplyPersistedProgression(state);
    }

    internal void ApplyPersistedProgression(CharacterProgression state)
    {
        (Level, Exp, CurrentHp, CurrentMp, Money) = state;
        Alive = CurrentHp > 0;
        if (ActiveCharacter is { } character)
        {
            ActiveCharacter = character with { Level = Level, Exp = Exp, Hp = CurrentHp, Mp = CurrentMp, Money = Money };
        }
    }

    public SPlayerStatUpdatePacket BuildStatUpdatePacket() => new()
    {
        Hp = CurrentHp,
        Mp = CurrentMp,
        Drain = 0,
        MaxHp = MaxHp,
        MaxMp = MaxMp,
        Power = 50 + Level * 2,
        Endurance = 50 + Level * 2,
        AttackMin = 80 + Level * 25 + BonusAttack,
        AttackMax = 120 + Level * 35 + BonusAttack,
        AttackPhysicalMin = 80 + Level * 25 + BonusAttack,
        AttackPhysicalMax = 120 + Level * 35 + BonusAttack,
        AttackMagicalMin = 80 + Level * 25 + BonusAttack,
        AttackMagicalMax = 120 + Level * 35 + BonusAttack,
        TotalAttack = 120 + Level * 35 + BonusAttack,
        Defense = 80 + Level * 15 + BonusDefense,
        DefensePhysical = 80 + Level * 15 + BonusDefense,
        DefenseMagical = 80 + Level * 15 + BonusDefense,
        TotalDefense = 80 + Level * 15 + BonusDefense,
        RunSpeedBonus = MountId != 0 ? (short)130 : (short)0,
        Level = (ushort)Level,
        TrueLevel = Level,
        Alive = Alive,
        Condition = 120,
        ConditionMax = 120,
        Stamina = 1000,
        StaminaMax = 1000
    };

    internal static bool IsWorldPosition(float x, float y, float z) =>
        MathF.Abs(x) <= 1_000_000f && MathF.Abs(y) <= 1_000_000f && MathF.Abs(z) <= 1_000_000f;

    public bool UpdatePosition(float x, float y, float z, short heading)
    {
        if (!IsWorldPosition(x, y, z))
            return false;

        // Ignore subnormal/origin corruption (e.g. from malformed packet decode)
        if (MathF.Abs(x) < 1e-3f && MathF.Abs(y) < 1e-3f && MathF.Abs(z) < 1e-3f)
            return false;

        X = x;
        Y = y;
        Z = z;
        Heading = heading;
        return true;
    }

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
                ActiveCharacter = null;
                GameId = 0;
                TemplateId = 0;
                MountId = 0;
                ActiveSkill = null;
                SkillCooldowns.Clear();
                SkillInvincibleUntil = 0;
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
