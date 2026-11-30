namespace Procurement.Core.Enums
{
    public enum MatchConfidence
    {
        Unknown,
        Low,
        Medium,
        High,
        Verified,
        Exact,
        // Appended (stored as int). Set on a mapping in Supplier Mapping: this supplier doesn't sell
        // the article, so sourcing skips it until a code is filled in again (30 nov 2026, Leen).
        Rejected
    }

    public enum PackagingType
    {
        Any,
        OriginalReel,
        ReReel,
        EitherReel,
        CutTape,
        Tray,
        Tube,
        // Appended (not inserted) so the stored int values of the existing members stay the same.
        Bulk
    }

    public enum ReelType
    {
        ManufacturerOriginal,
        SupplierReReel
    }

    public enum OfferStatus
    {
        Active,
        Selected,
        Rejected,
        Expired
    }

    public enum SelectionMode
    {
        Automatic,
        Manual
    }
}
