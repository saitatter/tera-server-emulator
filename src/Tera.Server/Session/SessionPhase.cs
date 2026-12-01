// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Server;

[Flags]
public enum SessionPhase
{
    Connecting = 1,
    Lobby = 2,
    LoadingWorld = 4,
    InWorld = 8,
    Any = Connecting | Lobby | LoadingWorld | InWorld
}
