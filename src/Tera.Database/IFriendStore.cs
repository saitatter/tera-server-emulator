// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

public sealed record FriendRecord(int CharacterId, int FriendId, string FriendName);
public sealed record BlockedUserRecord(int CharacterId, int BlockId, string BlockedName);

public interface IFriendStore
{
    IReadOnlyList<FriendRecord> GetFriends(int characterId);
    int AddFriend(int characterId, string friendName);
    bool RemoveFriend(int characterId, int friendId);
    IReadOnlyList<BlockedUserRecord> GetBlockedUsers(int characterId);
    int BlockUser(int characterId, string blockedName);
    bool UnblockUser(int characterId, int blockId);
    bool IsBlocked(int characterId, string playerName);
}
