namespace Procurement.Core.Enums
{
    /// <summary>
    /// Full lifecycle of a (merged) PurchaseOrder — spec correction, aug 2026: this used to be two
    /// separate enums (PurchaseOrderStatus for the ERP-side PO, SupplierOrderStatusEnum for the
    /// actual supplier-side order) because PurchaseOrder and SupplierOrder used to be two entities.
    /// They're the same thing now (see PurchaseOrder.cs), so one status enum covers both: Created is
    /// the ERP-only state right after CreatePurchaseOrderAsync, before any supplier-side submission
    /// (or forever, for a supplier whose adapter doesn't support Ordering — a manual process).
    /// </summary>
    public enum PurchaseOrderStatus
    {
        Created,
        Submitted,
        Acknowledged,
        Confirmed,
        PartiallyConfirmed,
        Backorder,
        PartiallyShipped,
        Shipped,
        Completed,
        Cancelled,
        Rejected
    }

    public enum ApprovalDecision
    {
        Pending,
        Approved,
        Rejected
    }

    /// <summary>
    /// How a PO reaches the supplier after it was created in MAX (30 nov 2026, Leen approved the
    /// outline "Opzet: bestelmethode per leverancier"). Stored as int on UniPro_Procurement_Supplier.
    /// </summary>
    public enum OrderMethod
    {
        /// <summary>Placed automatically through the supplier's API (DigiKey, Farnell, Mouser).</summary>
        Api = 0,
        /// <summary>Leen orders on the supplier's site with an upload file (TME).</summary>
        Webshop = 1,
        /// <summary>The PO is e-mailed from MAX (Rutronik and the rest).</summary>
        Email = 2
    }

    public static class OrderMethods
    {
        /// <summary>Starting value per supplier: API where an Ordering API exists, TME by webshop, the rest by e-mail.</summary>
        public static OrderMethod DefaultFor(string supplierCode)
        {
            switch ((supplierCode ?? string.Empty).ToUpperInvariant())
            {
                case "DIGIKEY":
                case "FARNELL":
                case "MOUSER":
                    return OrderMethod.Api;
                case "TME":
                    return OrderMethod.Webshop;
                default:
                    return OrderMethod.Email;
            }
        }
    }
}
