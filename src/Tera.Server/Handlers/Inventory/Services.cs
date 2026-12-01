// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;

namespace Tera.Server.Handlers;

public sealed partial class InventoryHandlers
{
    internal IReadOnlyDictionary<int, long>? GetGatheringCooldowns(int characterId) =>
        _services?.GetGatheringCooldowns(characterId);

    internal bool TryHarvest(int characterId, GatheringRule rule) =>
        _services is not null && _services.Harvest(characterId, rule.Id, rule.Reward.ItemId, rule.Reward.Amount,
            Math.Clamp(rule.RespawnMs, 1000, 3_600_000));

    internal async Task<bool> TryHandleServiceCommandAsync(ClientSession session, string input, CancellationToken ct)
    {
        string[] words = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return false;
        string command = words[0].ToLowerInvariant();
        if (command is not ("!buy" or "!sell" or "!craft" or "!vault" or "!deposit" or "!withdraw" or "!upgrade" or "!companion"
            or "!broker" or "!listitem" or "!purchase" or "!unlist" or "!collectsales"))
            return false;
        if (_services is not { } store || session.ActiveCharacter is not { } character || !session.Alive)
        {
            await session.SendSystemChatAsync("This service requires a living character.", ct);
            return true;
        }

        var rules = session.Config.Gameplay;
        int characterId = character.Id;
        string message = "The transaction could not be completed.";
        bool changed = false;
        long? balance = null;
        switch (command)
        {
            case "!broker":
            {
                uint? filter = words.Length == 2 && uint.TryParse(words[1], out uint itemId) ? itemId : null;
                var listings = store.GetBrokerListings(filter);
                message = listings.Count == 0 ? "No broker listings."
                    : string.Join(", ", listings.Select(item => $"{item.Id}: #{item.ItemId} x{item.Amount} for {item.Price}g"));
                break;
            }
            case "!listitem" when words.Length == 4 && uint.TryParse(words[1], out uint listingSlot)
                && uint.TryParse(words[2], out uint listingAmount) && long.TryParse(words[3], out long totalPrice):
                if (_inventory.GetBySlot(characterId, SqliteInventoryStore.ContainerInventory, listingSlot) is { } listedItem
                    && store.ListBrokerItem(characterId, listedItem, listingAmount, totalPrice) is { } listing)
                {
                    await SendInventoryAsync(session, ct);
                    message = $"Listed item. Listing ID {listing}.";
                }
                break;
            case "!purchase" when words.Length == 2 && long.TryParse(words[1], out long purchase):
                balance = store.BuyBrokerListing(characterId, purchase);
                break;
            case "!unlist" when words.Length == 2 && long.TryParse(words[1], out long cancel):
                changed = store.CancelBrokerListing(characterId, cancel);
                break;
            case "!collectsales":
                balance = store.CollectBrokerProceeds(characterId);
                break;
            case "!companion":
            {
                var learned = store.GetCompanions(characterId);
                message = learned.Count == 0 ? "You have no registered companions."
                    : $"Companions: {string.Join(", ", learned)}. Use !companion <id> or !companion 0.";
                if (words.Length == 2 && uint.TryParse(words[1], out uint id))
                {
                    if (id == 0)
                    {
                        await _worldHandlers.SetCompanionAsync(session, null, ct);
                        message = "Companion dismissed.";
                    }
                    else if (learned.Contains(id) && Array.Find(rules.Companions, rule => rule.ItemId == id) is { } rule
                        && await _worldHandlers.SetCompanionAsync(session, rule, ct))
                    {
                        message = $"Summoned companion #{id}.";
                    }
                }
                break;
            }
            case "!buy" or "!sell":
            {
                var vendor = rules.Vendors.FirstOrDefault(v => _worldHandlers.CanTalkToNpc(session, v.Npc));
                if (vendor is null)
                {
                    message = "Move closer to a merchant.";
                    break;
                }
                if (words.Length != 3 || !uint.TryParse(words[1], out uint id)
                    || !uint.TryParse(words[2], out uint amount) || amount is 0 or > 9999)
                {
                    message = command == "!buy" ? "Use !buy <item id> <quantity>." : "Use !sell <bag slot> <quantity>.";
                    break;
                }
                if (command == "!buy")
                {
                    var offer = Array.Find(vendor.Offers, offer => offer.ItemId == id);
                    if (ValidPrice(offer?.BuyPrice, amount))
                        balance = store.Exchange(characterId, [new(id, (int)amount)], -offer!.BuyPrice * amount);
                }
                else if (_inventory.GetBySlot(characterId, SqliteInventoryStore.ContainerInventory, id) is { } item)
                {
                    var offer = Array.Find(vendor.Offers, offer => offer.ItemId == item.ItemId);
                    if (ValidPrice(offer?.SellPrice, amount))
                        balance = store.Sell(characterId, item, amount, offer!.SellPrice * amount);
                }
                break;
            }
            case "!craft" when words.Length == 2 && int.TryParse(words[1], out int recipeId):
            {
                var recipe = Array.Find(rules.Recipes, recipe => recipe.Id == recipeId);
                if (recipe is null && _catalog.FindCraftingRecipe(recipeId) is { } dcRecipe)
                    recipe = new RecipeRule(dcRecipe.Id, dcRecipe.Materials, new Tera.DataCenter.QuestItemAmount(dcRecipe.ResultItemId, dcRecipe.ResultCount));
                if (recipe is not null && session.Level >= recipe.MinimumLevel
                    && recipe.Output is { ItemId: > 0, Amount: > 0 and <= int.MaxValue }
                    && recipe.Materials is { Length: > 0 }
                    && recipe.Materials.All(item => item is { ItemId: > 0, Amount: > 0 and <= int.MaxValue }))
                {
                    QuestInventoryChange[] changes =
                    [
                        ..recipe.Materials.Select(item => new QuestInventoryChange(item.ItemId, -(int)item.Amount)),
                        new(recipe.Output.ItemId, (int)recipe.Output.Amount)
                    ];
                    balance = store.Exchange(characterId, changes, 0);
                }
                break;
            }
            case "!vault":
            {
                var items = _inventory.GetByCharacter(characterId, SqliteInventoryStore.ContainerVault);
                message = items.Count == 0 ? "Your vault is empty."
                    : string.Join(", ", items.Take(20).Select(item => $"Slot {item.Slot}: #{item.ItemId} x{item.Amount}"));
                break;
            }
            case "!deposit" or "!withdraw" when words.Length == 3 && uint.TryParse(words[1], out uint from)
                && uint.TryParse(words[2], out uint to):
            {
                bool deposit = command == "!deposit";
                uint bag = SqliteInventoryStore.ContainerInventory;
                uint vault = SqliteInventoryStore.ContainerVault;
                changed = _inventory.MoveOrSwap(characterId, deposit ? bag : vault, from, deposit ? vault : bag, to, allowSwap: false);
                break;
            }
            case "!upgrade" when words.Length == 2 && uint.TryParse(words[1], out uint slot):
            {
                var item = _inventory.GetBySlot(characterId, SqliteInventoryStore.ContainerInventory, slot);
                var rule = item is null ? null : Array.Find(rules.Upgrades, rule => rule.ItemId == item.ItemId);
                if (item is not null && rule is { MaterialAmount: > 0, MaterialId: > 0 } && item.Enchant < rule.MaximumLevel)
                    balance = store.Upgrade(characterId, item, new QuestInventoryChange(rule.MaterialId, -rule.MaterialAmount), rule.Cost);
                break;
            }
        }

        if (balance is { } money)
        {
            session.ApplyPersistedProgression(new CharacterProgression(session.Level, session.Exp, session.CurrentHp, session.CurrentMp, money));
            changed = true;
        }
        if (changed)
        {
            message = "Transaction completed.";
            await SendInventoryAsync(session, ct);
        }
        await session.SendSystemChatAsync(message, ct);
        return true;

        static bool ValidPrice(long? price, uint amount) => price is > 0 && price <= long.MaxValue / amount;
    }
}
