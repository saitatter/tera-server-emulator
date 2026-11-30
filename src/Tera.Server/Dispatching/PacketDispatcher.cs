// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Tera.Protocol;

namespace Tera.Server.Dispatching;

public delegate Task PacketHandlerDelegate(ClientSession session, byte[] packet, CancellationToken ct);

/// <summary>
/// Attribute-driven packet dispatcher inspired by MHServerEmu / darkblood-server-emulator.
/// Discovers all [PacketHandler(GameOpcode.X)] methods across domain handler modules once at startup.
/// </summary>
public sealed class PacketDispatcher(OpcodeMap opcodes)
{
    private readonly record struct RegisteredHandler(PacketHandlerDelegate Invoke, bool Quiet, SessionPhase Phase);

    private readonly Dictionary<ushort, RegisteredHandler> _handlers = new();

    public int HandlerCount => _handlers.Count;

    public void RegisterModule(object handlerModule, SessionPhase phase = SessionPhase.Any)
    {
        Type type = handlerModule.GetType();
        foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var attrs = method.GetCustomAttributes<PacketHandlerAttribute>().ToArray();
            if (attrs.Length == 0) continue;

            var del = (PacketHandlerDelegate)Delegate.CreateDelegate(typeof(PacketHandlerDelegate), handlerModule, method);

            foreach (var attr in attrs)
            {
                if (!opcodes.TryGetOpcode(attr.Opcode.ToString(), out ushort code))
                    throw new InvalidOperationException($"No opcode assigned to {attr.Opcode}.");
                if (_handlers.ContainsKey(code))
                    throw new InvalidOperationException($"Duplicate packet handler registered for {attr.Opcode} ({code}).");

                _handlers[code] = new RegisteredHandler(del, attr.Quiet, attr.Phase == 0 ? phase : attr.Phase);
            }
        }
    }

    public async Task DispatchAsync(ClientSession session, ushort opcode, byte[] packet, CancellationToken ct)
    {
        if (_handlers.TryGetValue(opcode, out var entry))
        {
            if ((entry.Phase & session.Phase) == 0)
                return;

            if (!entry.Quiet)
                Console.WriteLine($"[Session {session.SessionId}] C->S {opcodes.GetNameOrHex(opcode)} ({packet.Length} bytes)");

            await entry.Invoke(session, packet, ct);
            return;
        }

        Console.WriteLine($"[Session {session.SessionId}] C->S {opcodes.GetNameOrHex(opcode)} ({packet.Length} bytes)");
        int previewLen = Math.Min(packet.Length, 32);
        Console.WriteLine($"[Session {session.SessionId}] Unhandled payload preview: {Convert.ToHexString(packet.AsSpan(0, previewLen))}");
    }
}
