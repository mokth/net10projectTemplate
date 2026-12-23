using ErpWeb.Model.Entities.Inventory;

namespace ErpWeb.Core.Sales;

/// <summary>
/// Formats actionable Item Master UOM/pack validation messages for Sales documents when
/// <see cref="Inventory.IvItemPackPolicy.ResolveDocumentFactor"/> rejects a stock-controlled item.
/// </summary>
internal static class SaItemPackValidationMessage
{
    public static string Format(string itemCode, IvStockMaster item, string packError)
    {
        if (string.IsNullOrWhiteSpace(item.SellingUom))
        {
            return $"Item '{itemCode}' has no Selling UOM in Item Master. Set Selling UOM and save the item before continuing.";
        }

        if (string.IsNullOrWhiteSpace(item.StdUom))
        {
            return $"Item '{itemCode}' has no Standard UOM in Item Master. Set Standard UOM and save the item before continuing.";
        }

        return $"Item '{itemCode}': {packError} Update the Selling UOM / Std Pack Size in Item Master.";
    }
}
