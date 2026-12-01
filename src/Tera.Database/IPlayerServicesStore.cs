// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

/// <summary>
/// Atomic SQLite-backed player service transactions: gathering cooldowns,
/// companion registration, crafting/vendor exchanges, upgrades, and broker listings.
/// </summary>
public interface IPlayerServicesStore
{
    IReadOnlyDictionary<int, long> GetGatheringCooldowns(int characterId);
    bool Harvest(int characterId, int nodeId, uint itemId, uint quantity, int respawnMs);
    IReadOnlyList<uint> GetCompanions(int characterId);
    bool RegisterCompanion(int characterId, uint itemId);
    long? Exchange(int characterId, IReadOnlyList<QuestInventoryChange> changes, long moneyDelta);
    long? Sell(int characterId, InventoryItemRecord item, uint amount, long proceeds);
    long? Upgrade(int characterId, InventoryItemRecord item, QuestInventoryChange material, long cost);
    IReadOnlyList<BrokerListing> GetBrokerListings(uint? itemId);
    long? ListBrokerItem(int seller, InventoryItemRecord item, uint amount, long price);
    long? BuyBrokerListing(int buyer, long listingId);
    bool CancelBrokerListing(int seller, long listingId);
    long? CollectBrokerProceeds(int seller);
}
