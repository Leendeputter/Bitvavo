namespace Procurement.Suppliers.Farnell
{
    /// <summary>
    /// ApiKey is populated by CompositionRoot from the SharedSecrets database
    /// (Procurement.Data.Secrets.SecretSettings, same as UniPro; edited via Beheer > App Secrets) — never from App.config or source control. Never write it to the audit
    /// log either.
    /// </summary>
    public class FarnellOptions
    {
        public string ApiKey { get; set; }

        /// <summary>
        /// Key for the Order API ("api_key" header), registered separately at Farnell (30 nov 2026:
        /// putting the ordering key in ApiKey made product search answer 403 "Developer Inactive").
        /// Empty = fall back to ApiKey.
        /// </summary>
        public string OrderApiKey { get; set; }

        /// <summary>
        /// Contract pricing (27 nov 2026, Leen got these from Farnell): with both filled in, every
        /// product search is signed (userInfo.customerId/timestamp/signature) and Farnell answers with
        /// the account's own prices. Empty = list prices. From App Secrets, never from config.
        /// </summary>
        public string CustomerId { get; set; }
        public string SecretKey { get; set; }
        public bool IsSandbox { get; set; } = true;

        /// <summary>
        /// Farnell's "trade account number" (confirmed by the user, 21 okt 2026 — "Is dat ons
        /// klantnummer bij Farnell?" — yes) — the Order API's "tradeAccount" field, required to mint
        /// a JWT via POST /auth/token. Reuses the same generic Supplier.AccountId column DigiKey
        /// already populates (not DigiKey-specific in the schema), same reasoning as Ordering's
        /// BuyerContact/ShippingContact fields: avoids a new EF-mapped column (and the schema-regen
        /// script that would trigger, which also wipes Supplier credentials).
        /// </summary>
        public string AccountId { get; set; }

        /// <summary>When true, the adapter never calls the HTTP layer and returns fixed/deterministic mock data instead. Set to false only once ApiKey is real and the Ordering API contract (see FarnellAdapter) has been confirmed.</summary>
        public bool UseMockData { get; set; } = true;

        /// <summary>
        /// element14/Farnell's "storeInfo.id" parameter, which selects both the national store
        /// (pricing/stock/currency) and language. "nl.farnell.com" is Farnell's Dutch storefront —
        /// unconfirmed against real API docs/account setup, override here if Farnell's onboarding
        /// says otherwise.
        /// </summary>
        public string StoreId { get; set; } = "nl.farnell.com";
    }
}
