using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Procurement.Core.Enums;
using Procurement.Core.Exceptions;
using Procurement.Core.Interfaces;

namespace Procurement.Suppliers.Farnell.Http
{
    /// <summary>
    /// Real Farnell/element14 REST client. The Product Search API (api.element14.com) authenticates
    /// via an API key passed as a query-string parameter (no OAuth), so unlike DigiKey there is no
    /// token to acquire/cache for search/pricing — every call just needs
    /// "callInfo.apiKey"/"callInfo.responseDataFormat" appended. Only exercised when
    /// FarnellOptions.UseMockData is explicitly set to false — not yet tried against a real account
    /// (no API key available at the time this was written).
    ///
    /// The separate Order API (api.farnell.com, spec pasted by the user 21 okt 2026 — see README,
    /// since partner.element14.com is blocked for this session) is a different host with a
    /// different auth scheme entirely: an "api_key" header plus a per-call JWT minted via
    /// /auth/token. Unlike DigiKey's long-lived, rotating OAuth refresh token (persisted to
    /// Supplier.RefreshTokenEncrypted, managed internally by DigiKeyHttpClientWrapper), Farnell's
    /// JWT has no documented refresh/expiry story at all — so this deliberately does NOT cache or
    /// manage it internally the way DigiKeyHttpClientWrapper does. FarnellAdapter mints one fresh
    /// JWT at the start of each order-placement attempt (AuthenticateOrderingAsync) and threads it
    /// explicitly through GetOrderingAsync/PostOrderingAsync — simpler to reason about than an
    /// implicit cache with unknown expiry semantics, at the cost of one extra call per order vs.
    /// DigiKey's reuse-until-it-fails approach.
    /// </summary>
    public class FarnellHttpClientWrapper : IFarnellOrderingHttpClient, IDisposable
    {
        private readonly FarnellOptions _options;
        private readonly HttpClient _httpClient;
        private readonly HttpClient _orderingHttpClient;

        public FarnellHttpClientWrapper(FarnellOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            // Farnell may answer gzip/deflate-compressed (30 nov 2026, Leen: "Unexpected character
            // encountered while parsing value: \uFFFD" on Place Order): unpacked here, and JSON asked for.
            _httpClient = new HttpClient(NewHandler())
            {
                BaseAddress = new Uri("https://api.element14.com/")
            };
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            _orderingHttpClient = new HttpClient(NewHandler())
            {
                BaseAddress = new Uri("https://api.farnell.com/")
            };
            _orderingHttpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        private static HttpClientHandler NewHandler() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        };

        /// <summary>
        /// A body that is no text at all (still compressed in a way we can't unpack, or a binary error
        /// page) gives a clear error with the step, HTTP status, Content-Type and Content-Encoding,
        /// instead of Json.NET's "Unexpected character encountered while parsing value".
        /// </summary>
        private static void EnsureReadable(string api, HttpMethod method, string relativeUrl, HttpResponseMessage response, string body)
        {
            if (string.IsNullOrEmpty(body)) return;
            var sample = body.Length > 200 ? body.Substring(0, 200) : body;
            var unreadable = 0;
            foreach (var c in sample)
                if (c == '\uFFFD' || (char.IsControl(c) && c != '\r' && c != '\n' && c != '\t'))
                    unreadable++;
            if (unreadable == 0) return;

            var contentType = response.Content?.Headers?.ContentType?.ToString() ?? "-";
            var encoding = response.Content?.Headers?.ContentEncoding == null ? "-" : string.Join(",", response.Content.Headers.ContentEncoding);
            if (encoding.Length == 0) encoding = "-";
            var path = relativeUrl.Split('?')[0];
            throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.UnknownError,
                $"{api} {method} {path}: antwoord is geen leesbare tekst (HTTP {(int)response.StatusCode}, Content-Type {contentType}, " +
                $"Content-Encoding {encoding}, {body.Length} tekens).");
        }

        public async Task<string> GetAsync(string relativeUrl)
        {
            return await SendAsync(HttpMethod.Get, relativeUrl, null).ConfigureAwait(false);
        }

        public async Task<string> PostAsync(string relativeUrl, string jsonBody)
        {
            return await SendAsync(HttpMethod.Post, relativeUrl, jsonBody).ConfigureAwait(false);
        }

        private async Task<string> SendAsync(HttpMethod method, string relativeUrl, string jsonBody)
        {
            var url = AppendAuthQuery(relativeUrl);
            using (var request = new HttpRequestMessage(method, url))
            {
                if (jsonBody != null)
                    request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                HttpResponseMessage response;
                try
                {
                    response = await _httpClient.SendAsync(request).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.Timeout,
                        "Could not reach Farnell/element14 API.", ex);
                }

                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                EnsureReadable("Farnell API", method, relativeUrl, response, body);

                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                    response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.AuthenticationError,
                        $"Farnell API returned {(int)response.StatusCode}: {body}");
                }
                if (response.StatusCode == (System.Net.HttpStatusCode)429)
                {
                    throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.RateLimit,
                        "Farnell API rate limit exceeded.");
                }
                if (!response.IsSuccessStatusCode)
                {
                    throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.UnknownError,
                        $"Farnell API returned {(int)response.StatusCode}: {body}");
                }

                return body;
            }
        }

        private string AppendAuthQuery(string relativeUrl)
        {
            var separator = relativeUrl.Contains("?") ? "&" : "?";
            return $"{relativeUrl}{separator}callInfo.apiKey={Uri.EscapeDataString(_options.ApiKey ?? string.Empty)}" +
                   "&callInfo.responseDataFormat=JSON" +
                   $"&storeInfo.id={Uri.EscapeDataString(_options.StoreId ?? string.Empty)}" +
                   ContractPricingQuery(relativeUrl);
        }

        /// <summary>
        /// element14's signed request for contract prices (27 nov 2026): userInfo.customerId,
        /// userInfo.timestamp (UTC, yyyy-MM-ddTHH:mm:ss.fff) and userInfo.signature =
        /// Base64(HMAC-SHA1(secret key, operation name + timestamp)). The operation name follows the
        /// search type: id → searchByPremierFarnellPartNumber, manuPartNum → searchByManufacturerPartNumber,
        /// otherwise searchByKeyword. Empty when no customer id/secret key is set.
        /// </summary>
        private string ContractPricingQuery(string relativeUrl)
        {
            if (string.IsNullOrWhiteSpace(_options.CustomerId) || string.IsNullOrWhiteSpace(_options.SecretKey)) return string.Empty;
            if (relativeUrl.IndexOf("catalog/products", StringComparison.OrdinalIgnoreCase) < 0) return string.Empty;

            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
            var signature = Sign(OperationName(relativeUrl), timestamp, _options.SecretKey.Trim());
            return $"&userInfo.customerId={Uri.EscapeDataString(_options.CustomerId.Trim())}" +
                   $"&userInfo.timestamp={Uri.EscapeDataString(timestamp)}" +
                   $"&userInfo.signature={Uri.EscapeDataString(signature)}";
        }

        internal static string OperationName(string relativeUrl)
        {
            var decoded = Uri.UnescapeDataString(relativeUrl);
            if (decoded.IndexOf("term=id:", StringComparison.OrdinalIgnoreCase) >= 0) return "searchByPremierFarnellPartNumber";
            if (decoded.IndexOf("term=manuPartNum:", StringComparison.OrdinalIgnoreCase) >= 0) return "searchByManufacturerPartNumber";
            return "searchByKeyword";
        }

        internal static string Sign(string operationName, string timestamp, string secretKey)
        {
            using (var hmac = new System.Security.Cryptography.HMACSHA1(Encoding.UTF8.GetBytes(secretKey)))
                return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(operationName + timestamp)));
        }

        /// <summary>
        /// POST /auth/token with the "api_key" header and a {"tradeAccount": "..."} body; the spec's
        /// documented success response is {"Authorization": "string"} — that string is the JWT to
        /// pass as a bearer token on every subsequent ordering call.
        ///
        /// The Order API's "api_key" header uses FarnellOptions.OrderApiKey (a separate key from
        /// Farnell's Order API registration, confirmed 30 nov 2026), falling back to ApiKey when empty.
        /// </summary>
        public async Task<string> AuthenticateOrderingAsync(string tradeAccount)
        {
            _lastTradeAccount = tradeAccount;
            var body = Newtonsoft.Json.JsonConvert.SerializeObject(new { tradeAccount });
            var responseJson = await SendOrderingAsync(HttpMethod.Post, "auth/token", body, jwt: null).ConfigureAwait(false);
            var dto = Deserialize<FarnellAuthTokenResponse>(responseJson);
            if (string.IsNullOrEmpty(dto?.Authorization))
            {
                throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.AuthenticationError,
                    "Farnell /auth/token did not return an Authorization token.");
            }
            return dto.Authorization;
        }

        public Task<string> GetOrderingAsync(string relativeUrl, string jwt) =>
            SendOrderingAsync(HttpMethod.Get, relativeUrl, null, jwt);

        public Task<string> PostOrderingAsync(string relativeUrl, string jsonBody, string jwt) =>
            SendOrderingAsync(HttpMethod.Post, relativeUrl, jsonBody, jwt);

        // 30 nov 2026, Leen: 403 ERR_JWT_TOKEN_EXPIRED right after a fresh /auth/token. Farnell's docs
        // don't say how the token goes back, so on that error the other form is tried once
        // ("Bearer <jwt>" vs. the bare token), then a new token once; the form that works is kept.
        private bool _bareToken;
        private string _lastTradeAccount;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _renewedTokens =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>();

        private async Task<string> SendOrderingAsync(HttpMethod method, string relativeUrl, string jsonBody, string jwt)
        {
            if (jwt != null && _renewedTokens.TryGetValue(jwt, out var renewed)) jwt = renewed;

            var triedOtherForm = false;
            var triedNewToken = false;
            while (true)
            {
                var (response, body) = await SendOrderingOnceAsync(method, relativeUrl, jsonBody, jwt).ConfigureAwait(false);
                using (response)
                {
                    EnsureReadable("Farnell Order API", method, relativeUrl, response, body);

                    if (jwt != null && IsTokenExpired(response, body))
                    {
                        if (!triedOtherForm && !jwt.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                        {
                            triedOtherForm = true;
                            _bareToken = !_bareToken;
                            continue;
                        }
                        if (!triedNewToken && !string.IsNullOrEmpty(_lastTradeAccount))
                        {
                            triedNewToken = true;
                            var fresh = await AuthenticateOrderingAsync(_lastTradeAccount).ConfigureAwait(false);
                            _renewedTokens[jwt] = fresh;
                            jwt = fresh;
                            continue;
                        }
                        throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.AuthenticationError,
                            $"Farnell Order API {method} {relativeUrl.Split('?')[0]} returned {(int)response.StatusCode}: {body} " +
                            $"({DescribeToken(jwt)}; geprobeerd met en zonder 'Bearer ' en met een nieuw token)");
                    }

                    if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                        response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.AuthenticationError,
                            $"Farnell Order API {method} {relativeUrl.Split('?')[0]} returned {(int)response.StatusCode}: {body}");
                    }
                    if (response.StatusCode == (System.Net.HttpStatusCode)429)
                    {
                        throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.RateLimit,
                            "Farnell Order API rate limit exceeded.");
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.UnknownError,
                            $"Farnell Order API {method} {relativeUrl.Split('?')[0]} returned {(int)response.StatusCode}: {body}");
                    }
                    return body;
                }
            }
        }

        private async Task<(HttpResponseMessage Response, string Body)> SendOrderingOnceAsync(HttpMethod method, string relativeUrl, string jsonBody, string jwt)
        {
            using (var request = new HttpRequestMessage(method, relativeUrl))
            {
                var orderKey = string.IsNullOrWhiteSpace(_options.OrderApiKey) ? _options.ApiKey : _options.OrderApiKey;
                request.Headers.Add("api_key", orderKey ?? string.Empty);
                if (jwt != null)
                {
                    var value = jwt.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || _bareToken ? jwt : "Bearer " + jwt;
                    request.Headers.TryAddWithoutValidation("Authorization", value);
                }
                if (jsonBody != null)
                    request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                HttpResponseMessage response;
                try
                {
                    response = await _orderingHttpClient.SendAsync(request).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.Timeout,
                        "Could not reach Farnell Order API.", ex);
                }
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return (response, body);
            }
        }

        private static bool IsTokenExpired(HttpResponseMessage response, string body) =>
            (response.StatusCode == System.Net.HttpStatusCode.Unauthorized || response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            && body != null && body.IndexOf("ERR_JWT_TOKEN_EXPIRED", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>The token's own iat/exp next to this PC's clock, for the error (no secrets: only times).</summary>
        internal static string DescribeToken(string jwt)
        {
            try
            {
                var token = jwt.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? jwt.Substring(7) : jwt;
                var parts = token.Split('.');
                if (parts.Length < 2) return "token is geen JWT";
                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                var json = Newtonsoft.Json.Linq.JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                string Time(string name) => json[name] == null ? "-" :
                    DateTimeOffset.FromUnixTimeSeconds((long)json[name]).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss") + " UTC";
                return $"token iat {Time("iat")}, exp {Time("exp")}, klok hier {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC";
            }
            catch (Exception)
            {
                return "token niet te lezen";
            }
        }

        private static T Deserialize<T>(string json) where T : class
        {
            try
            {
                return Newtonsoft.Json.JsonConvert.DeserializeObject<T>(json);
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                throw new SupplierException(FarnellAdapter.Code, SupplierErrorCode.UnknownError,
                    "Could not parse Farnell Order API response: " + ex.Message + " Begin: " + (json == null ? "(leeg)" : json.Length > 150 ? json.Substring(0, 150) : json), ex);
            }
        }

        public void Dispose()
        {
            _httpClient?.Dispose();
            _orderingHttpClient?.Dispose();
        }
    }
}
