using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Procurement.Core.Enums;
using Procurement.Core.Exceptions;
using Procurement.Core.Interfaces;

namespace Procurement.Suppliers.TME.Http
{
    /// <summary>
    /// TME API v2 client (30 nov 2026, documentation pasted by Leen: "API tokens generated after May
    /// 14, 2026 can only be used with the current API version (v2)"). Replaces the v1 client, which
    /// signed POSTs to Products/*.json with HMAC-SHA1.
    ///
    /// v2 is OAuth 2.0: POST https://api.tme.eu/auth/token, HTTP Basic auth with the 50-character
    /// token as user name and the 20-character application secret as password, form body
    /// grant_type=client_credentials. The answer's access_token (valid 300 s) goes on every call as
    /// "Authorization: Bearer ...". Requests are plain GETs (/products, /products/search,
    /// /products/data). There is one address for everything; v2 has no separate sandbox.
    /// </summary>
    public class TmeHttpClientWrapper : ISupplierHttpClient, IDisposable
    {
        private const string BaseUrl = "https://api.tme.eu/";
        private static readonly TimeSpan RenewBeforeExpiry = TimeSpan.FromSeconds(30);

        private readonly TmeOptions _options;
        private readonly HttpClient _httpClient;
        private readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);
        private string _accessToken;
        private DateTime _accessTokenExpiresAt;

        public TmeHttpClientWrapper(TmeOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _httpClient = new HttpClient { BaseAddress = new Uri(BaseUrl) };
        }

        public async Task<string> GetAsync(string relativeUrl)
        {
            var token = await GetAccessTokenAsync().ConfigureAwait(false);
            using (var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("en"));
                var body = await SendAsync(request).ConfigureAwait(false);
                return body;
            }
        }

        public Task<string> PostAsync(string relativeUrl, string jsonBody) =>
            throw new NotSupportedException("TME API v2: product calls are GET requests; use GetAsync.");

        private async Task<string> GetAccessTokenAsync()
        {
            if (_accessToken != null && DateTime.UtcNow < _accessTokenExpiresAt) return _accessToken;

            await _tokenLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_accessToken != null && DateTime.UtcNow < _accessTokenExpiresAt) return _accessToken;

                if (string.IsNullOrWhiteSpace(_options.Token) || string.IsNullOrWhiteSpace(_options.ApiKey))
                    throw new SupplierException(TmeAdapter.Code, SupplierErrorCode.AuthenticationError,
                        "TME: token of application secret ontbreekt in App Secrets (TmeToken / TmeApiKey).");

                // A new client_credentials grant each time: simpler than the refresh_token grant and
                // allowed by the documentation; one sourcing run rarely needs more than one token.
                using (var request = new HttpRequestMessage(HttpMethod.Post, "auth/token"))
                {
                    var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.Token.Trim() + ":" + _options.ApiKey.Trim()));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                    request.Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("grant_type", "client_credentials") });

                    var body = await SendAsync(request).ConfigureAwait(false);
                    var dto = JsonConvert.DeserializeObject<TmeTokenResponse>(body);
                    if (string.IsNullOrEmpty(dto?.AccessToken))
                        throw new SupplierException(TmeAdapter.Code, SupplierErrorCode.AuthenticationError,
                            "TME /auth/token gaf geen access_token terug.");

                    _accessToken = dto.AccessToken;
                    var lifetime = TimeSpan.FromSeconds(dto.ExpiresIn > 0 ? dto.ExpiresIn : 300);
                    _accessTokenExpiresAt = DateTime.UtcNow + lifetime - RenewBeforeExpiry;
                    return _accessToken;
                }
            }
            finally
            {
                _tokenLock.Release();
            }
        }

        private async Task<string> SendAsync(HttpRequestMessage request)
        {
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new SupplierException(TmeAdapter.Code, SupplierErrorCode.Timeout, "Could not reach TME API.", ex);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                    response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    _accessToken = null;
                    throw new SupplierException(TmeAdapter.Code, SupplierErrorCode.AuthenticationError,
                        $"TME API returned {(int)response.StatusCode}: {body}");
                }
                if (response.StatusCode == (System.Net.HttpStatusCode)429)
                    throw new SupplierException(TmeAdapter.Code, SupplierErrorCode.RateLimit, "TME API rate limit exceeded.");
                if (!response.IsSuccessStatusCode)
                    throw new SupplierException(TmeAdapter.Code, SupplierErrorCode.UnknownError,
                        $"TME API returned {(int)response.StatusCode}: {body}");
                return body;
            }
        }

        public void Dispose()
        {
            _httpClient.Dispose();
            _tokenLock.Dispose();
        }

        private class TmeTokenResponse
        {
            [JsonProperty("access_token")] public string AccessToken { get; set; }
            [JsonProperty("token_type")] public string TokenType { get; set; }
            [JsonProperty("expires_in")] public int ExpiresIn { get; set; }
            [JsonProperty("refresh_token")] public string RefreshToken { get; set; }
        }
    }
}
