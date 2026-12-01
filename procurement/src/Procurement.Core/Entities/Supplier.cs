using System.Collections.Generic;
using Procurement.Core.Enums;

namespace Procurement.Core.Entities
{
    /// <summary>Master record for a configured supplier (DigiKey, Farnell, ...).</summary>
    public class Supplier
    {
        public int Id { get; set; }
        public string SupplierCode { get; set; }
        public string Name { get; set; }

        /// <summary>MAX Part_Vendor.VENID_07 that identifies this supplier in MAX — used to translate MAX's vendor-part cross-reference into SupplierProductMapping rows. Editable via Instellingen (§8.6) since it's MAX-environment-specific, not a code constant.</summary>
        public string VendorId { get; set; }

        public bool IsSandbox { get; set; }

        /// <summary>How a PO reaches this supplier after it is in MAX (30 nov 2026): API, webshop or e-mail from MAX.</summary>
        public OrderMethod OrderMethod { get; set; }

        /// <summary>Webshop page that "Open webshop" opens (method Webshop), e.g. TME's upload page.</summary>
        public string OrderWebshopUrl { get; set; }
        public bool UseMockData { get; set; }

        // LEGACY (until 13 nov 2026): supplier credentials used to be stored here, encrypted with
        // Procurement's own PROCUREMENT_SECRET_KEY. They now live in the shared SharedSecrets
        // database, the same way UniPro2026 stores its secrets (Procurement.Data.Secrets.SecretSettings,
        // edited via Beheer > App Secrets). These four columns are kept, still mapped, only so
        // LegacySupplierCredentialMigration can copy their values over once — nothing else reads or
        // writes them anymore. Deliberately not dropped yet (same caution UniPro applied to its old
        // UniPro2026_AppSecrets table): remove them once the move is confirmed on every database.
        public string ClientIdEncrypted { get; set; }
        public string ClientSecretEncrypted { get; set; }
        public string ApiKeyEncrypted { get; set; }
        public string RefreshTokenEncrypted { get; set; }

        // Account/shipping-contact info a real Ordering API call needs (confirmed so far against
        // DigiKey's Ordering v3 OrderRequest.BuyerContact/ShippingContact — modeled generically here,
        // not DigiKey-specifically, since any supplier's real order-placement will need broadly the
        // same shape: an account reference plus a shipping contact/address). Editable per supplier
        // via Instellingen's "Verzendgegevens bewerken" dialog, unlike ClientId/ClientSecret/ApiKey
        // this is plain (not encrypted) — an account number and a shipping address aren't secrets.
        public string AccountId { get; set; }
        public string ContactName { get; set; }
        public string ContactEmail { get; set; }
        public string ContactTelephone { get; set; }

        /// <summary>DigiKey's "BillingAccount" (1 dec 2026, Leen: "Billing Account en CustomerID zijn verschillend"); empty = not sent.</summary>
        public string BillingAccount { get; set; }
        public string AddressLine1 { get; set; }
        public string AddressLine2 { get; set; }
        public string City { get; set; }
        public string Province { get; set; }
        public string PostalCode { get; set; }
        public string CountryCode { get; set; }

        public virtual List<SupplierCapabilityRecord> Capabilities { get; set; } = new List<SupplierCapabilityRecord>();
    }

    /// <summary>Persisted row of the capability matrix from spec §5, one row per (Supplier, Capability).</summary>
    public class SupplierCapabilityRecord
    {
        public int Id { get; set; }
        public int SupplierId { get; set; }
        public virtual Supplier Supplier { get; set; }

        /// <summary>Name of the capability, e.g. "ProductSearch", "Pricing", "Ordering", "Shipment", "Tracking", "Invoice".</summary>
        public string Capability { get; set; }
        public CapabilityStatus Status { get; set; }
    }
}
