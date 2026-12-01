// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Server;

internal readonly record struct WorldSpace(int ZoneId, long SessionId = 0, int Visit = 0)
{
    public bool IsPrivate => SessionId != 0;
}
