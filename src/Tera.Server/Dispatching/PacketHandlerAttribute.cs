// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Protocol;

namespace Tera.Server.Dispatching;

/// <summary>
/// Binds a domain handler method to a strongly-typed <see cref="GameOpcode"/>.
/// Hardcoded integer opcodes are forbidden by design.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class PacketHandlerAttribute : Attribute
{
    public GameOpcode Opcode { get; }
    public bool Quiet { get; }
    public SessionPhase Phase { get; init; }

    public PacketHandlerAttribute(GameOpcode opcode, bool quiet = false)
    {
        Opcode = opcode;
        Quiet = quiet;
    }
}
