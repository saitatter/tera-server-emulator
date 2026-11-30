// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

public sealed record FriendRecord(int CharacterId, int FriendId, string FriendName);

public interface IFriendStore
{
    IReadOnlyList<FriendRecord> GetFriends(int characterId);
    int AddFriend(int characterId, string friendName);
    bool RemoveFriend(int characterId, int friendId);
}
