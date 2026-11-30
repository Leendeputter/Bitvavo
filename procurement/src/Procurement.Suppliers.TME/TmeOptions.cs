namespace Procurement.Suppliers.TME
{
    /// <summary>
    /// Token/ApiKey are populated by CompositionRoot from the SharedSecrets database
    /// (Procurement.Data.Secrets.SecretSettings, same as UniPro; edited via Beheer > App Secrets) — never from App.config or source control.
    /// </summary>
    public class TmeOptions
    {
        /// <summary>API v2 (30 nov 2026): the 50-character token from developers.tme.eu, the user name of the Basic auth on /auth/token.</summary>
        public string Token { get; set; }

        /// <summary>API v2: the 20-character application secret, the password of the Basic auth on /auth/token.</summary>
        public string ApiKey { get; set; }

        /// <summary>TME's country/language/currency parameters, required on every request. Defaulted for a Dutch company/EUR pricing — unconfirmed against real API docs.</summary>
        public string Country { get; set; } = "NL";
        public string Language { get; set; } = "EN";
        public string Currency { get; set; } = "EUR";

        /// <summary>No longer used: API v2 has one address (api.tme.eu) and no separate sandbox.</summary>
        public bool IsSandbox { get; set; } = true;

        /// <summary>When true, the adapter never calls the HTTP layer and returns fixed/deterministic mock data instead. Set to false only once Token/ApiKey are real and the Order API contract (see TmeAdapter) has been confirmed.</summary>
        public bool UseMockData { get; set; } = true;
    }
}
