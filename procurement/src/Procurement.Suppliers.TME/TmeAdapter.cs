using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Procurement.Core.Enums;
using Procurement.Core.Exceptions;
using Procurement.Core.Interfaces;
using Procurement.Core.Mocking;
using Procurement.Core.Models;
using Procurement.Suppliers.TME.Http;

namespace Procurement.Suppliers.TME
{
    public class TmeAdapter : ISupplierAdapter
    {
        public const string Code = "TME";

        private readonly TmeOptions _options;
        private readonly ISupplierHttpClient _httpClient;

        // Lines kept alongside the result so GetOrderStatusAsync can echo a per-line mock
        // confirmation back (MockOrderConfirmationBuilder) — CreateOrderAsync's own result has no
        // line-level detail, only totals.
        private static readonly ConcurrentDictionary<string, (SupplierOrderResult Result, List<SupplierOrderRequestLine> Lines)> OrdersByIdempotencyKey =
            new ConcurrentDictionary<string, (SupplierOrderResult Result, List<SupplierOrderRequestLine> Lines)>();

        public string SupplierCode => Code;

        public SupplierCapabilities Capabilities { get; } = new SupplierCapabilities
        {
            ProductSearch = CapabilityStatus.Supported,
            Pricing = CapabilityStatus.Supported,
            Availability = CapabilityStatus.Supported,
            Packaging = CapabilityStatus.Supported,
            // ManualProcess, not Supported (confirmed 21 okt 2026 — two documents pasted by the
            // user: TME's own "TME API (V2.0 Current Version)" overview and a developer-account
            // setup guide): the confirmed TME API is product/catalog-only — search, prices, stock,
            // delivery, parameters, documents. No order-placement or order-status endpoint exists
            // anywhere in either document. The user's own guess ("ordering zou wel mogelijk moeten
            // zijn via EDI") may be right, but EDI is a fundamentally different integration (a
            // trading-partner file/message exchange, not a REST call) that neither document
            // describes — nothing here guesses at one. ProcessOrderConfirmationsAsync and
            // PlaceSupplierPurchaseOrderAsync both skip an adapter whose capability isn't Supported,
            // so TME orders now fall through to "place/track manually" instead of hitting
            // CreateOrderAsync/GetOrderStatusAsync's still-unimplemented real-mode throw.
            Ordering = CapabilityStatus.ManualProcess,
            OrderStatus = CapabilityStatus.ManualProcess,
            Shipment = CapabilityStatus.ManualProcess,
            Tracking = CapabilityStatus.ManualProcess,
            Invoice = CapabilityStatus.ManualProcess
        };

        public TmeAdapter(TmeOptions options, ISupplierHttpClient httpClient = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _httpClient = httpClient;
        }

        public async Task<IReadOnlyList<SupplierProduct>> SearchProductsAsync(ProductSearchRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            if (string.IsNullOrWhiteSpace(request.ManufacturerPartNumber))
            {
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound,
                    "ManufacturerPartNumber is required to search TME.");
            }

            if (_options.UseMockData)
            {
                var product = TmeMockDataProvider.BuildProduct(request.Manufacturer, request.ManufacturerPartNumber);
                return new List<SupplierProduct> { product };
            }

            var results = await SearchAsync(request.ManufacturerPartNumber).ConfigureAwait(false);
            if (results.Count == 0)
            {
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound,
                    $"TME found no products for '{request.ManufacturerPartNumber}'.");
            }

            return results.Select(p => MapSearchProduct(p, request)).ToList();
        }

        public async Task<SupplierProduct> GetProductAsync(string supplierPartNumber)
        {
            EnsureKnownPart(supplierPartNumber);

            if (_options.UseMockData)
            {
                var isExample = supplierPartNumber == "TME-CRCW060310K0FKEA";
                return new SupplierProduct
                {
                    SupplierPartNumber = supplierPartNumber,
                    Manufacturer = isExample ? TmeMockDataProvider.ExampleManufacturer : "(onbekend)",
                    ManufacturerPartNumber = isExample ? TmeMockDataProvider.ExampleMpn : supplierPartNumber,
                    Description = isExample
                        ? $"{TmeMockDataProvider.ExampleManufacturer} {TmeMockDataProvider.ExampleMpn}"
                        : supplierPartNumber,
                    MatchConfidence = isExample ? MatchConfidence.Exact : MatchConfidence.Medium,
                    DatasheetUrl = $"https://www.tme.eu/datasheets/{supplierPartNumber}.pdf"
                };
            }

            var dto = await FetchProductDetailAsync(supplierPartNumber).ConfigureAwait(false);
            return MapProduct(dto);
        }

        public async Task<SupplierAvailability> GetAvailabilityAsync(string supplierPartNumber)
        {
            EnsureKnownPart(supplierPartNumber);

            if (_options.UseMockData)
                return TmeMockDataProvider.BuildAvailability(supplierPartNumber);

            var data = await FetchPricesAsync(supplierPartNumber).ConfigureAwait(false);
            return MapAvailability(supplierPartNumber, data);
        }

        public async Task<SupplierPricing> GetPricingAsync(string supplierPartNumber, int quantity)
        {
            if (quantity <= 0)
                throw new SupplierException(Code, SupplierErrorCode.InvalidQuantity, "Quantity must be positive.");
            EnsureKnownPart(supplierPartNumber);

            if (_options.UseMockData)
                return TmeMockDataProvider.BuildPricing(supplierPartNumber, quantity);

            var product = await FetchProductDetailAsync(supplierPartNumber).ConfigureAwait(false);
            var data = await FetchPricesAsync(supplierPartNumber).ConfigureAwait(false);
            return MapPricing(supplierPartNumber, product, data, quantity);
        }

        public async Task<IReadOnlyList<SupplierPackagingOption>> GetPackagingOptionsAsync(string supplierPartNumber, int quantity)
        {
            EnsureKnownPart(supplierPartNumber);

            if (_options.UseMockData)
                return TmeMockDataProvider.BuildPackagingOptions(supplierPartNumber, quantity);

            var product = await FetchProductDetailAsync(supplierPartNumber).ConfigureAwait(false);
            var data = await FetchPricesAsync(supplierPartNumber).ConfigureAwait(false);
            return MapPackagingOptions(supplierPartNumber, product, data, quantity);
        }

        // TME API v2 (30 nov 2026): GET products/search for searching, GET products for the product
        // itself (manufacturer, MOQ, multiple, statuses) and GET products/data for prices and stock.
        // A product is remembered for 2 minutes, so one sourcing asks TME once per call type.

        /// <summary>Sourcing log, set by ProcurementServices; every TME product is written to it once (field names unverified).</summary>
        public Action<string> Trace { get; set; }

        private static readonly TimeSpan RecentLifetime = TimeSpan.FromMinutes(2);
        private readonly ConcurrentDictionary<string, (DateTime At, JObject Value)> _recent =
            new ConcurrentDictionary<string, (DateTime At, JObject Value)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Statuses for which TME gives no usable offer (documentation "Products statuses").</summary>
        private static readonly string[] BlockingStatuses =
            { "NOT_IN_OFFER", "CANNOT_BE_ORDERED", "PRODUCT_BLOCKED", "INVALID", "ONLY_FOR_SPECIAL_ORDER" };

        private string Query(string action) =>
            $"{action}{(action.Contains("?") ? "&" : "?")}country={Uri.EscapeDataString(_options.Country ?? "NL")}";

        private async Task<JObject> GetJsonAsync(string relativeUrl)
        {
            RequireHttpClient();
            var json = await _httpClient.GetAsync(relativeUrl).ConfigureAwait(false);
            try
            {
                return TmeJson.Parse(json);
            }
            catch (Exception ex) when (!(ex is SupplierException))
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError, "TME: onverwacht antwoord: " + ex.Message, ex);
            }
        }

        private async Task<List<JObject>> SearchAsync(string keyword)
        {
            // phrase: 2..40 characters.
            var phrase = keyword.Trim();
            if (phrase.Length > 40) phrase = phrase.Substring(0, 40);
            var root = await GetJsonAsync(Query($"products/search?phrase={Uri.EscapeDataString(phrase)}&scope[]=products&limit=20")).ConfigureAwait(false);
            var products = TmeJson.Elements(root, "products");
            foreach (var p in products) LogOnce("zoeken", p);
            return products;
        }

        /// <summary>
        /// TME accepts only A-Z 0-9 ! % / + - . in a product symbol (30 nov 2026, Leen: 400
        /// E_INPUT_PARAMS_VALIDATION_ERROR on symbols[0]). Trimmed and upper-cased; a symbol with
        /// other characters (a space, a comma, an MPN with odd characters from Supplier Mapping)
        /// fails only this article, with a message saying which symbol.
        /// </summary>
        private static string NormalizeSymbol(string symbol)
        {
            var normalized = (symbol ?? string.Empty).Trim().ToUpperInvariant();
            var invalid = normalized.Where(c => !((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || "!%/+-.".IndexOf(c) >= 0))
                .Distinct().ToList();
            if (normalized.Length == 0 || invalid.Count > 0)
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound,
                    $"TME-symbool '{symbol}' bevat tekens die TME niet toestaat ({string.Join(" ", invalid.Select(c => c == ' ' ? "spatie" : "'" + c + "'"))}); " +
                    "pas de code aan in Supplier Mapping.");
            return normalized;
        }

        private async Task<JObject> FetchProductDetailAsync(string symbol)
        {
            symbol = NormalizeSymbol(symbol);
            var key = "product|" + symbol;
            if (_recent.TryGetValue(key, out var recent) && DateTime.UtcNow - recent.At < RecentLifetime) return recent.Value;

            var root = await GetJsonAsync(Query($"products?symbols[]={Uri.EscapeDataString(symbol)}")).ConfigureAwait(false);
            var elements = TmeJson.Elements(root);
            var dto = elements.FirstOrDefault(e => string.Equals(SymbolOf(e), symbol, StringComparison.OrdinalIgnoreCase)) ?? elements.FirstOrDefault();
            if (dto == null)
            {
                Trace?.Invoke("TME product: geen elementen in " + Shorten(root.ToString(Formatting.None)));
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound, $"TME found no product for '{symbol}'.");
            }
            LogOnce("product", dto);

            var blocking = TmeJson.Strings(dto, "product_statuses", "statuses", "product_status_list", "status_list")
                .Where(st => BlockingStatuses.Contains(st, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (blocking.Count > 0)
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound,
                    $"TME levert '{symbol}' niet: {string.Join(", ", blocking)}.");

            _recent[key] = (DateTime.UtcNow, dto);
            return dto;
        }

        /// <summary>Prices and stock (scope[]=prices, scope[]=stock).</summary>
        private async Task<JObject> FetchPricesAsync(string symbol)
        {
            symbol = NormalizeSymbol(symbol);
            var key = "data|" + symbol;
            if (_recent.TryGetValue(key, out var recent) && DateTime.UtcNow - recent.At < RecentLifetime) return recent.Value;

            await FetchProductDetailAsync(symbol).ConfigureAwait(false); // statuses first
            var root = await GetJsonAsync(Query(
                $"products/data?symbols[]={Uri.EscapeDataString(symbol)}&scope[]=prices&scope[]=stock&currency={Uri.EscapeDataString(_options.Currency ?? "EUR")}"))
                .ConfigureAwait(false);
            var elements = TmeJson.Elements(root);
            var dto = elements.FirstOrDefault(e => string.Equals(SymbolOf(e), symbol, StringComparison.OrdinalIgnoreCase)) ?? elements.FirstOrDefault();
            if (dto == null)
            {
                Trace?.Invoke("TME prijs/voorraad: geen elementen in " + Shorten(root.ToString(Formatting.None)));
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound, $"TME found no prices for '{symbol}'.");
            }
            LogOnce("prijs/voorraad", dto);
            _recent[key] = (DateTime.UtcNow, dto);
            return dto;
        }

        private readonly ConcurrentDictionary<string, bool> _logged = new ConcurrentDictionary<string, bool>();

        private void LogOnce(string what, JObject element)
        {
            if (Trace == null) return;
            var text = element.ToString(Formatting.None);
            if (!_logged.TryAdd(what + "|" + text.GetHashCode(), true)) return;
            Trace($"TME {what}: {Shorten(text)}");
        }

        private static string Shorten(string text) => text.Length > 1500 ? text.Substring(0, 1500) + "..." : text;

        private static string SymbolOf(JObject p) => TmeJson.Str(p, "symbol", "tme_symbol");
        private static string MpnOf(JObject p) => TmeJson.Str(p, "original_symbol", "mpn", "manufacturer_symbol", "manufacturer_part_number");
        private static string ManufacturerOf(JObject p) => TmeJson.Str(p, "producer", "manufacturer", "manufacturer_name", "producer_name");
        private static int StockOf(JObject p) => TmeJson.Int(p, "stock_quantity", "stock", "amount", "quantity", "in_stock", "available", "stock_amount");
        private static int MinAmountOf(JObject p) => TmeJson.Int(p, "min_amount", "minimum_amount", "moq", "minimum_order_quantity");
        private static int MultiplesOf(JObject p) => TmeJson.Int(p, "multiples", "multiplier", "order_multiple");

        private static SupplierProduct MapSearchProduct(JObject dto, ProductSearchRequest request)
        {
            var mpn = MpnOf(dto);
            var confidence = request != null && string.Equals(mpn, request.ManufacturerPartNumber, StringComparison.OrdinalIgnoreCase)
                ? MatchConfidence.Exact
                : MatchConfidence.Medium;
            return new SupplierProduct
            {
                SupplierPartNumber = SymbolOf(dto),
                Manufacturer = ManufacturerOf(dto),
                ManufacturerPartNumber = mpn,
                Description = TmeJson.Str(dto, "description"),
                MatchConfidence = confidence,
                DatasheetUrl = null
            };
        }

        private static SupplierProduct MapProduct(JObject dto) => new SupplierProduct
        {
            SupplierPartNumber = SymbolOf(dto),
            Manufacturer = ManufacturerOf(dto),
            ManufacturerPartNumber = MpnOf(dto),
            Description = TmeJson.Str(dto, "description"),
            MatchConfidence = MatchConfidence.Medium,
            DatasheetUrl = null
        };

        private static SupplierAvailability MapAvailability(string symbol, JObject data)
        {
            var stock = StockOf(data);
            var leadTimeDays = stock > 0 ? 0 : 14;
            return new SupplierAvailability
            {
                SupplierPartNumber = symbol,
                AvailableQuantity = stock,
                LeadTimeDays = leadTimeDays,
                EstimatedDeliveryDate = DateTime.UtcNow.AddDays(leadTimeDays),
                OnBackorder = stock <= 0
            };
        }

        /// <summary>
        /// One option: a full reel when TME sells only in steps of 1,000 or more (as Farnell), otherwise
        /// per piece in steps of the multiple.
        /// </summary>
        private static IReadOnlyList<SupplierPackagingOption> MapPackagingOptions(string symbol, JObject product, JObject data, int quantity)
        {
            var multiples = MultiplesOf(product) > 0 ? MultiplesOf(product) : MultiplesOf(data);
            var minAmount = MinAmountOf(product) > 0 ? MinAmountOf(product) : MinAmountOf(data);
            var isReel = multiples >= 1000;
            return new List<SupplierPackagingOption>
            {
                new SupplierPackagingOption
                {
                    SupplierPartNumber = symbol,
                    // TME's answer says nothing about tape, so per piece is Bulk, not cut tape (30 nov 2026,
                    // Leen: a CR2032 battery showed CutTape; TME packs it in trays and bags).
                    PackagingType = isReel ? PackagingType.OriginalReel : PackagingType.Bulk,
                    PackagingQuantity = isReel ? multiples : 1,
                    ReelType = isReel ? Core.Enums.ReelType.ManufacturerOriginal : (Core.Enums.ReelType?)null,
                    ReelingFee = 0m,
                    AvailableQuantity = StockOf(data),
                    MinimumOrderQuantity = minAmount > 0 ? minAmount : 0,
                    OrderMultiple = !isReel && multiples > 1 ? multiples : 0,
                    PriceBreaks = PriceBreaksOf(data)
                }
            };
        }

        private static List<PriceBreak> PriceBreaksOf(JObject data)
        {
            var list = TmeJson.ArrayOf(data, "prices", "price_list", "price_breaks");
            var breaks = (list ?? new JArray()).OfType<JObject>()
                .Select(pb => new PriceBreak
                {
                    BreakQuantity = TmeJson.Int(pb, "amount", "quantity", "from"),
                    UnitPrice = TmeJson.Dec(pb, "price_value", "price", "value", "unit_price", "net_price", "price_net")
                })
                .Where(pb => pb.BreakQuantity > 0 && pb.UnitPrice > 0m)
                .OrderBy(pb => pb.BreakQuantity)
                .ToList();
            return breaks.Count > 0 ? breaks : null;
        }

        private SupplierPricing MapPricing(string symbol, JObject product, JObject data, int quantity)
        {
            var priceBreaks = PriceBreaksOf(data) ?? new List<PriceBreak>();
            var applicable = priceBreaks.LastOrDefault(pb => pb.BreakQuantity <= quantity) ?? priceBreaks.FirstOrDefault();
            var minAmount = MinAmountOf(product) > 0 ? MinAmountOf(product) : MinAmountOf(data);
            var multiples = MultiplesOf(product) > 0 ? MultiplesOf(product) : MultiplesOf(data);
            return new SupplierPricing
            {
                SupplierPartNumber = symbol,
                RequestedQuantity = quantity,
                UnitPrice = applicable?.UnitPrice ?? 0m,
                Currency = TmeJson.Str(data, "currency") ?? (TmeJson.Get(data, "prices") is JObject prices ? TmeJson.Str(prices, "currency") : null) ?? _options.Currency ?? "EUR",
                MinimumOrderQuantity = minAmount > 0 ? minAmount : priceBreaks.FirstOrDefault()?.BreakQuantity ?? 1,
                OrderMultiple = multiples > 0 ? multiples : 1,
                PriceBreaks = priceBreaks
            };
        }

        public Task<SupplierOrderResult> CreateOrderAsync(SupplierOrderRequest request, string idempotencyKey)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new ArgumentNullException(nameof(idempotencyKey));

            if (!_options.UseMockData)
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "TME real-mode ordering is not implemented — the Ordering API contract is unconfirmed. " +
                    "Set UseMockData=true for TME, or place this order manually.");
            }

            if (OrdersByIdempotencyKey.TryGetValue(idempotencyKey, out var existing))
                return Task.FromResult(existing.Result);

            if (request.Lines == null || request.Lines.Count == 0)
            {
                throw new SupplierException(Code, SupplierErrorCode.InvalidQuantity, "Order has no lines.");
            }

            foreach (var line in request.Lines)
            {
                var availability = TmeMockDataProvider.BuildAvailability(line.SupplierPartNumber);
                if (line.Quantity > availability.AvailableQuantity)
                {
                    throw new SupplierException(Code, SupplierErrorCode.InsufficientStock,
                        $"Requested {line.Quantity} of {line.SupplierPartNumber} but only {availability.AvailableQuantity} available.");
                }
            }

            var orderTotal = request.Lines.Sum(l => l.Quantity * l.UnitPrice);
            var result = new SupplierOrderResult
            {
                Success = true,
                SupplierOrderNumber = $"TME{DateTime.UtcNow:yyyyMMddHHmmss}{new Random(idempotencyKey.GetHashCode()).Next(100, 999)}",
                Status = PurchaseOrderStatus.Acknowledged,
                OrderTotal = orderTotal,
                Currency = request.Currency ?? "EUR",
                SubmittedAt = DateTime.UtcNow
            };

            OrdersByIdempotencyKey[idempotencyKey] = (result, request.Lines);
            return Task.FromResult(result);
        }

        public Task<Core.Models.SupplierOrderStatus> GetOrderStatusAsync(string supplierOrderNumber)
        {
            if (!_options.UseMockData)
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "TME real-mode order status is not implemented — see CreateOrderAsync.");
            }

            var placed = OrdersByIdempotencyKey.Values.FirstOrDefault(o => o.Result.SupplierOrderNumber == supplierOrderNumber);
            if (placed.Result == null)
            {
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound,
                    $"No mock order found with number {supplierOrderNumber}.");
            }

            return Task.FromResult(new Core.Models.SupplierOrderStatus
            {
                SupplierOrderNumber = supplierOrderNumber,
                Status = PurchaseOrderStatus.Confirmed,
                ConfirmedAt = DateTime.UtcNow,
                Lines = placed.Lines.Select(l => MockOrderConfirmationBuilder.BuildLine(supplierOrderNumber, l)).ToList()
            });
        }

        public Task<bool> CancelOrderAsync(string supplierOrderNumber)
        {
            if (!_options.UseMockData)
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "TME real-mode order cancellation is not implemented — see CreateOrderAsync.");
            }

            var key = OrdersByIdempotencyKey.FirstOrDefault(kv => kv.Value.Result.SupplierOrderNumber == supplierOrderNumber).Key;
            if (key == null) return Task.FromResult(false);
            return Task.FromResult(OrdersByIdempotencyKey.TryRemove(key, out _));
        }

        private void RequireHttpClient()
        {
            if (_httpClient == null)
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "TmeAdapter has UseMockData=false but no ISupplierHttpClient was supplied.");
            }
        }

        private static T Deserialize<T>(string json) where T : class
        {
            try
            {
                return JsonConvert.DeserializeObject<T>(json);
            }
            catch (JsonException ex)
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "Could not parse TME API response.", ex);
            }
        }

        private static void EnsureKnownPart(string supplierPartNumber)
        {
            if (string.IsNullOrWhiteSpace(supplierPartNumber))
            {
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound, "SupplierPartNumber is required.");
            }
        }
    }
}
