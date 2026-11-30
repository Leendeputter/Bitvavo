using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Procurement.Core.Enums;
using Procurement.Core.Exceptions;
using Procurement.Core.Interfaces;
using Procurement.Core.Mocking;
using Procurement.Core.Models;
using Procurement.Suppliers.Farnell.Http;

namespace Procurement.Suppliers.Farnell
{
    public class FarnellAdapter : ISupplierAdapter
    {
        public const string Code = "FARNELL";

        private readonly FarnellOptions _options;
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
            // Ordering is real in real-mode now (21 okt 2026 — Order API spec pasted by the user,
            // see CreateRealOrderAsync below).
            Ordering = CapabilityStatus.Supported,
            // ManualProcess, not Supported: the Order API spec the user pasted (the full "APIs
            // available for managing orders" list, confirmed by the user to be the complete list)
            // has no order-status/order-history endpoint at all, only cart+submit. Processing Order
            // Confirmations skips an adapter whose OrderStatus isn't Supported, so this keeps that
            // step from attempting (and failing on) a call that doesn't exist, rather than Farnell
            // orders staying mock-only here too.
            OrderStatus = CapabilityStatus.ManualProcess,
            Shipment = CapabilityStatus.ManualProcess,
            Tracking = CapabilityStatus.ManualProcess,
            Invoice = CapabilityStatus.ManualProcess
        };

        /// <summary>
        /// Ship-to address chosen for the order currently being placed — set by the UI (MainForm,
        /// before calling ProcurementEngine.PlaceOrdersAsync) after showing the user a picker built
        /// from GetAvailableShipToAddressesAsync's live list, since Farnell's own default sometimes
        /// isn't the right one (user, 21 okt 2026: "dit gaat bij Farnell wel eens fout"). Null means
        /// "use whatever GetAvailableShipToAddressesAsync returns first" — the fallback a caller with
        /// no picker UI (e.g. a future console tester, mirroring DigiKeyOrderTester) gets for free.
        /// A single mutable property rather than a per-call parameter threaded through
        /// ISupplierAdapter: this app places orders one at a time from a single-user WinForms UI
        /// (same assumption ProcurementDbContext's own long-lived-single-instance design already
        /// makes), so there is never a second order's selection to clash with.
        /// </summary>
        public string SelectedShipToAddressId { get; set; }

        public FarnellAdapter(FarnellOptions options, ISupplierHttpClient httpClient = null)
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
                    "ManufacturerPartNumber is required to search Farnell.");
            }

            if (_options.UseMockData)
            {
                var product = FarnellMockDataProvider.BuildProduct(request.Manufacturer, request.ManufacturerPartNumber);
                return new List<SupplierProduct> { product };
            }

            var term = Uri.EscapeDataString($"manuPartNum:{request.ManufacturerPartNumber}");
            var products = await FetchProductsAsync($"catalog/products?term={term}&resultsSettings.responseGroup=large")
                .ConfigureAwait(false);

            if (products.Count == 0)
            {
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound,
                    $"Farnell found no products for '{request.ManufacturerPartNumber}'.");
            }

            return products.Select(p => MapProduct(p, request)).ToList();
        }

        public async Task<SupplierProduct> GetProductAsync(string supplierPartNumber)
        {
            EnsureKnownPart(supplierPartNumber);

            if (_options.UseMockData)
            {
                var isExample = supplierPartNumber == "FN-CRCW060310K0FKEA";
                return new SupplierProduct
                {
                    SupplierPartNumber = supplierPartNumber,
                    Manufacturer = isExample ? FarnellMockDataProvider.ExampleManufacturer : "(onbekend)",
                    ManufacturerPartNumber = isExample ? FarnellMockDataProvider.ExampleMpn : supplierPartNumber,
                    Description = isExample
                        ? $"{FarnellMockDataProvider.ExampleManufacturer} {FarnellMockDataProvider.ExampleMpn}"
                        : supplierPartNumber,
                    MatchConfidence = isExample ? MatchConfidence.Exact : MatchConfidence.Medium,
                    DatasheetUrl = $"https://www.farnell.com/datasheets/{supplierPartNumber}.pdf"
                };
            }

            var dto = await FetchProductBySkuAsync(supplierPartNumber).ConfigureAwait(false);
            return MapProduct(dto, null);
        }

        public async Task<SupplierAvailability> GetAvailabilityAsync(string supplierPartNumber)
        {
            EnsureKnownPart(supplierPartNumber);

            if (_options.UseMockData)
                return FarnellMockDataProvider.BuildAvailability(supplierPartNumber);

            var dto = await FetchProductBySkuAsync(supplierPartNumber).ConfigureAwait(false);
            return MapAvailability(dto);
        }

        public async Task<SupplierPricing> GetPricingAsync(string supplierPartNumber, int quantity)
        {
            if (quantity <= 0)
                throw new SupplierException(Code, SupplierErrorCode.InvalidQuantity, "Quantity must be positive.");
            EnsureKnownPart(supplierPartNumber);

            if (_options.UseMockData)
                return FarnellMockDataProvider.BuildPricing(supplierPartNumber, quantity);

            var dto = await FetchProductBySkuAsync(supplierPartNumber).ConfigureAwait(false);
            return MapPricing(dto, quantity);
        }

        public async Task<IReadOnlyList<SupplierPackagingOption>> GetPackagingOptionsAsync(string supplierPartNumber, int quantity)
        {
            EnsureKnownPart(supplierPartNumber);

            if (_options.UseMockData)
                return FarnellMockDataProvider.BuildPackagingOptions(supplierPartNumber, quantity);

            var dto = await FetchProductBySkuAsync(supplierPartNumber).ConfigureAwait(false);
            return await GetAllPackagingsAsync(dto, quantity).ConfigureAwait(false);
        }

        /// <summary>
        /// Every order code of the same manufacturer part as its own packaging option (user decision,
        /// 24 nov 2026: "Farnell heeft 3 verschillende ordercodes voor dit artikel", e.g. full reel
        /// 2121730, re-reel 1469669RL and cut tape 1469669). Each keeps its own price breaks, MOQ,
        /// multiple and stock, and the chosen offer orders its own code. Falls back to the mapped
        /// code alone when the search fails or finds nothing else.
        /// </summary>
        private async Task<IReadOnlyList<SupplierPackagingOption>> GetAllPackagingsAsync(FarnellProductDto mapped, int quantity)
        {
            var codes = new List<FarnellProductDto> { mapped };
            if (!string.IsNullOrWhiteSpace(mapped.ManufacturerPartNumber))
            {
                try
                {
                    var term = Uri.EscapeDataString($"manuPartNum:{mapped.ManufacturerPartNumber}");
                    var products = await FetchProductsAsync($"catalog/products?term={term}&resultsSettings.responseGroup=large")
                        .ConfigureAwait(false);
                    codes.AddRange(products.Where(p =>
                        !string.IsNullOrWhiteSpace(p.Sku)
                        && !string.Equals(p.Sku, mapped.Sku, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(p.ManufacturerPartNumber, mapped.ManufacturerPartNumber, StringComparison.OrdinalIgnoreCase)
                        && (string.IsNullOrWhiteSpace(mapped.BrandName) || string.IsNullOrWhiteSpace(p.BrandName)
                            || string.Equals(p.BrandName, mapped.BrandName, StringComparison.OrdinalIgnoreCase))));
                    foreach (var p in products.Where(p => !string.IsNullOrWhiteSpace(p.Sku)))
                        RememberProduct(p);
                }
                catch (SupplierException)
                {
                    // Only the mapped code then; sourcing with that one still works as before.
                }
            }

            // Another code without its own prices can't be compared, so it's left out; the mapped code always stays.
            var options = codes
                .GroupBy(c => c.Sku, StringComparer.OrdinalIgnoreCase)
                .Select(g => MapPackagingOption(g.First(), quantity))
                .Where(o => string.Equals(o.SupplierPartNumber, mapped.Sku, StringComparison.OrdinalIgnoreCase) || o.PriceBreaks != null)
                .ToList();

            if (Trace != null)
                foreach (var code in codes)
                    Trace($"Farnell {code.Sku}: {DescribeForLog(code)}");

            // A re-reel is cut from the same tape as its base code and comes in the same steps (24 nov 2026,
            // Leen: "RE_REEL (Min: 500 / Meerdere: 10)"; the rest came out as 6,058). When Farnell gives no
            // multiple for the "...RL" code, the base code's multiple is used.
            foreach (var reReel in options.Where(o => o.PackagingType == PackagingType.ReReel && o.OrderMultiple <= 1))
            {
                var baseCode = reReel.SupplierPartNumber.Substring(0, reReel.SupplierPartNumber.Length - 2);
                var baseOption = options.FirstOrDefault(o => string.Equals(o.SupplierPartNumber, baseCode, StringComparison.OrdinalIgnoreCase));
                if (baseOption != null && baseOption.OrderMultiple > 1)
                    reReel.OrderMultiple = baseOption.OrderMultiple;
            }

            // A per-piece code of a part that also comes on a (re-)reel is cut from that tape.
            if (options.Any(o => o.PackagingType == PackagingType.OriginalReel || o.PackagingType == PackagingType.ReReel))
                foreach (var loose in options.Where(o => o.PackagingType == PackagingType.Bulk))
                    loose.PackagingType = PackagingType.CutTape;

            return options;
        }

        // Pricing, availability and packaging each read the same product: remembered for a short
        // while so one sourcing doesn't ask Farnell three times for it (24 nov 2026, now that the
        // packaging step also searches the other order codes).
        private readonly ConcurrentDictionary<string, (DateTime At, FarnellProductDto Product)> _recentProducts =
            new ConcurrentDictionary<string, (DateTime At, FarnellProductDto Product)>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan RecentProductLifetime = TimeSpan.FromMinutes(2);

        private void RememberProduct(FarnellProductDto product) =>
            _recentProducts[product.Sku] = (DateTime.UtcNow, product);

        private async Task<FarnellProductDto> FetchProductBySkuAsync(string supplierPartNumber)
        {
            if (_recentProducts.TryGetValue(supplierPartNumber, out var recent) && DateTime.UtcNow - recent.At < RecentProductLifetime)
                return recent.Product;

            var dto = await FetchProductBySkuUncachedAsync(supplierPartNumber).ConfigureAwait(false);
            RememberProduct(dto);
            // Also under the asked code, e.g. "1857008RL/2130069", so pricing/stock/packaging ask once.
            if (!string.Equals(dto.Sku, supplierPartNumber, StringComparison.OrdinalIgnoreCase))
                _recentProducts[supplierPartNumber] = (DateTime.UtcNow, dto);
            return dto;
        }

        // element14's catalog/products endpoint returns pricing/stock/datasheets in the same
        // response as the product itself (no separate pricing/availability endpoints), so every
        // real-mode read method above funnels through this single-SKU lookup.
        private async Task<FarnellProductDto> FetchProductBySkuUncachedAsync(string supplierPartNumber)
        {
            // Two order codes in one MAX Part_Vendor field (30 nov 2026, Leen: "Voor Farnell hebben we
            // vaak 2 nummers in de part-vendor staan bv : 1857008RL/2130069. Beide zijn in principe goed").
            // Each is tried in turn, base codes before re-reels; the packaging step then adds the
            // part's other order codes as variants anyway, so the offers order a single real code.
            var codes = SplitCombinedCodes(supplierPartNumber);
            if (codes.Count > 1)
            {
                foreach (var code in codes)
                {
                    try
                    {
                        return await FetchProductBySkuUncachedAsync(code).ConfigureAwait(false);
                    }
                    catch (SupplierException ex) when (ex.ErrorCode == SupplierErrorCode.ProductNotFound)
                    {
                        // Try the next code.
                    }
                }
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound,
                    $"Farnell found no product for any of '{supplierPartNumber}'.");
            }

            var term = Uri.EscapeDataString($"id:{supplierPartNumber}");
            var products = await FetchProductsAsync($"catalog/products?term={term}&resultsSettings.responseGroup=large")
                .ConfigureAwait(false);

            var dto = products.FirstOrDefault();
            if (dto == null && supplierPartNumber.Length > 2 && supplierPartNumber.EndsWith("RL", StringComparison.OrdinalIgnoreCase))
            {
                // A re-reel code ("1469669RL") not found on its own: its base code (cut tape) is the same
                // part, and the packaging step adds the re-reel back when Farnell lists it (24 nov 2026).
                var baseTerm = Uri.EscapeDataString($"id:{supplierPartNumber.Substring(0, supplierPartNumber.Length - 2)}");
                dto = (await FetchProductsAsync($"catalog/products?term={baseTerm}&resultsSettings.responseGroup=large")
                    .ConfigureAwait(false)).FirstOrDefault();
            }
            if (dto == null)
            {
                throw new SupplierException(Code, SupplierErrorCode.ProductNotFound,
                    $"Farnell found no product for '{supplierPartNumber}'.");
            }
            return dto;
        }

        private static readonly System.Text.RegularExpressions.Regex FarnellOrderCode =
            new System.Text.RegularExpressions.Regex(@"^\d{6,8}[A-Z]{0,3}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// "1857008RL/2130069" -> ["2130069", "1857008RL"]: split on / , ; or spaces, but only when every
        /// part looks like a Farnell order code (digits, optionally "RL" or similar), so a single code is
        /// never cut up. Base codes come first, re-reels ("...RL") last. One code -> just that code.
        /// </summary>
        internal static IReadOnlyList<string> SplitCombinedCodes(string supplierPartNumber)
        {
            var single = new List<string> { supplierPartNumber };
            if (string.IsNullOrWhiteSpace(supplierPartNumber)) return single;
            var parts = supplierPartNumber.Split(new[] { '/', ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim().ToUpperInvariant())
                .Where(p => p.Length > 0)
                .Distinct()
                .ToList();
            if (parts.Count < 2 || !parts.All(p => FarnellOrderCode.IsMatch(p))) return single;
            return parts.OrderBy(p => p.EndsWith("RL", StringComparison.Ordinal) ? 1 : 0).ToList();
        }

        private async Task<List<FarnellProductDto>> FetchProductsAsync(string relativeUrl)
        {
            RequireHttpClient();
            var responseJson = await _httpClient.GetAsync(relativeUrl).ConfigureAwait(false);
            var response = Deserialize<FarnellSearchResponse>(responseJson);

            // element14 wraps the result differently depending on which query type was used
            // (part number vs. keyword vs. manufacturer part number search) — response wrapper
            // name is unconfirmed against a real account, so all three known wrapper names are
            // tried before giving up.
            var result = response?.Result ?? response?.ManufacturerPartNumberResult ?? response?.KeywordResult;
            return result?.Products ?? new List<FarnellProductDto>();
        }

        private static SupplierProduct MapProduct(FarnellProductDto dto, ProductSearchRequest request)
        {
            var confidence = request != null &&
                              string.Equals(dto.ManufacturerPartNumber, request.ManufacturerPartNumber, StringComparison.OrdinalIgnoreCase)
                ? MatchConfidence.Exact
                : MatchConfidence.Medium;

            return new SupplierProduct
            {
                SupplierPartNumber = dto.Sku,
                Manufacturer = dto.BrandName,
                ManufacturerPartNumber = dto.ManufacturerPartNumber,
                Description = dto.DisplayName,
                MatchConfidence = confidence,
                DatasheetUrl = dto.Datasheets?.FirstOrDefault()?.Url
            };
        }

        private static SupplierAvailability MapAvailability(FarnellProductDto dto)
        {
            var available = dto.Stock?.Level ?? 0;
            // element14's product search response has no explicit lead-time field for in-stock
            // parts; approximated the same way as DigiKey (0 when in stock, a conservative
            // fallback otherwise) until a real response shows an actual lead-time field.
            var leadTimeDays = available > 0 ? 0 : 14;

            return new SupplierAvailability
            {
                SupplierPartNumber = dto.Sku,
                AvailableQuantity = available,
                LeadTimeDays = leadTimeDays,
                EstimatedDeliveryDate = DateTime.UtcNow.AddDays(leadTimeDays),
                OnBackorder = available <= 0
            };
        }

        private static SupplierPricing MapPricing(FarnellProductDto dto, int quantity)
        {
            var priceBreaks = (dto.Prices ?? new List<FarnellPriceDto>())
                .Select(p => new PriceBreak { BreakQuantity = p.From, UnitPrice = p.Cost })
                .OrderBy(pb => pb.BreakQuantity)
                .ToList();

            var applicable = priceBreaks.LastOrDefault(pb => pb.BreakQuantity <= quantity) ?? priceBreaks.FirstOrDefault();

            int.TryParse(dto.MinimumOrderQuantityRaw, out var moq);
            var multiple = OrderMultipleOf(dto);

            return new SupplierPricing
            {
                SupplierPartNumber = dto.Sku,
                RequestedQuantity = quantity,
                UnitPrice = applicable?.UnitPrice ?? 0m,
                Currency = dto.Prices?.FirstOrDefault()?.Currency ?? "EUR",
                MinimumOrderQuantity = moq > 0 ? moq : 1,
                OrderMultiple = multiple > 0 ? multiple : 1,
                PriceBreaks = priceBreaks
            };
        }

        /// <summary>
        /// One Farnell order code as a packaging option. element14 has one code per packaging form;
        /// which form it is, is read from the code itself (24 nov 2026):
        /// - ends in "RL": re-reel (Farnell's own reel, cut to length);
        /// - sold only in whole multiples of a large quantity (multiple or MOQ of 1000 or more, the
        ///   two equal when both are given): full manufacturer reel of that size;
        /// - otherwise cut tape, sold per piece above its MOQ in steps of its multiple.
        /// </summary>
        private static SupplierPackagingOption MapPackagingOption(FarnellProductDto dto, int quantity)
        {
            var multiple = OrderMultipleOf(dto);
            int.TryParse(dto.MinimumOrderQuantityRaw, out var moq);
            int.TryParse(dto.PackSizeRaw, out var packSize);

            var priceBreaks = (dto.Prices ?? new List<FarnellPriceDto>())
                .Where(p => p.Cost > 0m)
                .Select(p => new PriceBreak { BreakQuantity = p.From, UnitPrice = p.Cost })
                .OrderBy(pb => pb.BreakQuantity)
                .ToList();

            var option = new SupplierPackagingOption
            {
                SupplierPartNumber = dto.Sku,
                AvailableQuantity = dto.Stock?.Level ?? 0,
                MinimumOrderQuantity = moq > 0 ? moq : 0,
                OrderMultiple = multiple > 1 ? multiple : 0,
                PriceBreaks = priceBreaks.Count > 0 ? priceBreaks : null,
                ReelingFee = 0m
            };

            var isReReel = dto.Sku.EndsWith("RL", StringComparison.OrdinalIgnoreCase);
            var reelSize = multiple > 1 ? multiple : moq > 1 ? moq : packSize > 1 ? packSize : 0;
            // Not on unitOfMeasure: Farnell's cut tape code 1469672 (sold per 10) has "reel" in it too
            // and became a "reel of 10" (24 nov 2026, Leen: "dat is zeker geen OriginalReel bij dat aantal").
            var isFullReel = !isReReel && reelSize >= 1000 && (multiple <= 1 || moq <= 0 || moq == multiple);

            if (isReReel)
            {
                option.PackagingType = PackagingType.ReReel;
                option.ReelType = Core.Enums.ReelType.SupplierReReel;
                option.PackagingQuantity = 1;
            }
            else if (isFullReel)
            {
                option.PackagingType = PackagingType.OriginalReel;
                option.ReelType = Core.Enums.ReelType.ManufacturerOriginal;
                // Reel size: the multiple, else the MOQ (a full-reel code sells whole reels only),
                // and only then the needed quantity (24 nov 2026: 2 × 6,600 instead of 1 × 10,000).
                option.PackagingQuantity = reelSize > 1 ? reelSize : quantity;
                option.OrderMultiple = 0;
            }
            else
            {
                // Cut tape only when Farnell says tape or reel ("EACH (SUPPLIED ON CUT TAPE FROM REEL)");
                // otherwise loose pieces, e.g. a CR2032 battery "PER STUK" (30 nov 2026, Leen: "Ik zie
                // ook Cuttape staan in de packaging in offers, Is dat logisch?"). GetAllPackagingsAsync
                // still makes it cut tape when the same part also has a reel code.
                var unit = dto.UnitOfMeasure ?? string.Empty;
                option.PackagingType = unit.IndexOf("TAPE", StringComparison.OrdinalIgnoreCase) >= 0 || unit.IndexOf("REEL", StringComparison.OrdinalIgnoreCase) >= 0
                    ? PackagingType.CutTape
                    : PackagingType.Bulk;
                option.PackagingQuantity = 1;
            }

            return option;
        }

        /// <summary>Sourcing log (24 nov 2026), set by ProcurementServices; null = no logging.</summary>
        public Action<string> Trace { get; set; }

        /// <summary>The fields that decide the packaging, as Farnell sent them, for the log.</summary>
        private static string DescribeForLog(FarnellProductDto dto)
        {
            var parts = new List<string>
            {
                $"translatedMinimumOrderQuality={dto.MinimumOrderQuantityRaw ?? "-"}",
                $"translatedMultipleQuality={dto.OrderMultipleRaw ?? "-"}",
                $"orderMultiples={dto.OrderMultiplesRaw ?? "-"}",
                $"unitOfMeasure={dto.UnitOfMeasure ?? "-"}",
                $"packSize={dto.PackSizeRaw ?? "-"}",
                "prices=" + string.Join(" ", (dto.Prices ?? new List<FarnellPriceDto>()).Select(p => $"{p.From}+:{p.Cost}"))
            };
            if (dto.Extra != null)
                parts.AddRange(dto.Extra
                    .Where(f => f.Value != null && f.Value.Type != Newtonsoft.Json.Linq.JTokenType.Object && f.Value.Type != Newtonsoft.Json.Linq.JTokenType.Array)
                    .Select(f => $"{f.Key}={f.Value}"));
            return string.Join("; ", parts);
        }

        private static int OrderMultipleOf(FarnellProductDto dto)
        {
            if (int.TryParse(dto.OrderMultipleRaw, out var multiple) && multiple > 0) return multiple;
            if (int.TryParse(dto.OrderMultiplesRaw, out multiple) && multiple > 0) return multiple;
            if (dto.Extra != null)
                foreach (var field in dto.Extra.Where(f => f.Key.IndexOf("multiple", StringComparison.OrdinalIgnoreCase) >= 0))
                    if (field.Value != null && field.Value.Type != Newtonsoft.Json.Linq.JTokenType.Object && field.Value.Type != Newtonsoft.Json.Linq.JTokenType.Array
                        && int.TryParse(field.Value.ToString(), out multiple) && multiple > 0)
                        return multiple;
            return 0;
        }

        public Task<SupplierOrderResult> CreateOrderAsync(SupplierOrderRequest request, string idempotencyKey)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new ArgumentNullException(nameof(idempotencyKey));

            if (!_options.UseMockData)
                return CreateRealOrderAsync(request, idempotencyKey);

            if (OrdersByIdempotencyKey.TryGetValue(idempotencyKey, out var existing))
                return Task.FromResult(existing.Result);

            if (request.Lines == null || request.Lines.Count == 0)
            {
                throw new SupplierException(Code, SupplierErrorCode.InvalidQuantity, "Order has no lines.");
            }

            foreach (var line in request.Lines)
            {
                var availability = FarnellMockDataProvider.BuildAvailability(line.SupplierPartNumber);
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
                SupplierOrderNumber = $"FN{DateTime.UtcNow:yyyyMMddHHmmss}{new Random(idempotencyKey.GetHashCode()).Next(100, 999)}",
                Status = PurchaseOrderStatus.Acknowledged,
                OrderTotal = orderTotal,
                Currency = request.Currency ?? "EUR",
                SubmittedAt = DateTime.UtcNow
            };

            OrdersByIdempotencyKey[idempotencyKey] = (result, request.Lines);
            return Task.FromResult(result);
        }

        /// <summary>
        /// Order API spec pasted by the user 21 okt 2026 (partner.element14.com/order, blocked for
        /// this session — see README). Unlike DigiKey's Ordering v3 (one atomic POST), this is a
        /// stateful cart: mint a JWT, add each line, explicitly clear any stale cart state first
        /// (the spec has no "is this cart empty" check, and a previous failed attempt could have
        /// left items behind — same idempotency concern CancelOrderAsync's mock-mode removal
        /// already guards against, just for a different failure mode), pick a shipping address and
        /// method, then review and submit.
        /// </summary>
        private async Task<SupplierOrderResult> CreateRealOrderAsync(SupplierOrderRequest request, string idempotencyKey)
        {
            RequireHttpClient();
            if (!(_httpClient is IFarnellOrderingHttpClient orderingClient))
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "FarnellAdapter's ISupplierHttpClient does not support the Order API (expected a FarnellHttpClientWrapper).");
            }
            if (string.IsNullOrWhiteSpace(_options.AccountId))
            {
                throw new SupplierException(Code, SupplierErrorCode.AuthenticationError,
                    "Farnell Account ID (jullie Farnell-klantnummer) ontbreekt: vul het in via Settings > Suppliers > FARNELL > Edit Shipping Details... > Account ID, en log daarna opnieuw in.");
            }
            if (request.Lines == null || request.Lines.Count == 0)
            {
                throw new SupplierException(Code, SupplierErrorCode.InvalidQuantity, "Order has no lines.");
            }

            var jwt = await orderingClient.AuthenticateOrderingAsync(_options.AccountId).ConfigureAwait(false);

            await ClearCartAsync(orderingClient, jwt).ConfigureAwait(false);

            await orderingClient.PostOrderingAsync("cart/addItem", AddItemJson(request.Lines), jwt)
                .ConfigureAwait(false);

            var addresses = await GetAvailableShipToAddressesViaAsync(orderingClient, jwt).ConfigureAwait(false);
            if (addresses.Count == 0)
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "Farnell account has no shipping addresses configured (GET /order/shipping_address returned none).");
            }
            var chosenAddressId = !string.IsNullOrEmpty(SelectedShipToAddressId)
                ? SelectedShipToAddressId
                : addresses[0].AddressId;
            await orderingClient.PostOrderingAsync("order/shipping_address",
                JsonConvert.SerializeObject(new FarnellConfirmAddressRequest { AddressId = chosenAddressId }), jwt)
                .ConfigureAwait(false);

            var methodsJson = await orderingClient.GetOrderingAsync("order/shipping_methods", jwt).ConfigureAwait(false);
            var methodsResponse = Deserialize<FarnellShippingMethodsResponse>(methodsJson);
            var methods = methodsResponse?.UsableShippingMode ?? new List<FarnellShippingMethodDto>();
            // The cheapest method, not Farnell's "preferred" one (30 nov 2026, Leen: "Bij Expresslevering
            // wordt bijna 15 euro extra gerekend ... Ik wil uiteraard niet voor iedere levering 15 euro
            // extra betalen"). Equal price: Farnell's preferred first. A price that can't be read goes last.
            var chosenMethod = ChooseShippingMethod(methods);
            Trace?.Invoke("Farnell verzendmethoden: " + string.Join("; ", methods.Select(m =>
                $"{m.ShippingMethodDesc} ({m.ShippingMethodId}) {m.ShippingMethodPrice}{(IsTrue(m.ShippingPreferredMethod) ? " [preferred]" : "")}"))
                + (chosenMethod == null ? "" : $" -> gekozen: {chosenMethod.ShippingMethodDesc} {chosenMethod.ShippingMethodPrice}"));
            if (chosenMethod == null)
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "Farnell returned no usable shipping methods (GET /order/shipping_methods).");
            }
            await orderingClient.PostOrderingAsync("order/shipping_method",
                JsonConvert.SerializeObject(new FarnellConfirmShippingMethodRequest { ShippingMethodId = chosenMethod.ShippingMethodId }), jwt)
                .ConfigureAwait(false);

            var reviewJson = await orderingClient.GetOrderingAsync("order/order_review", jwt).ConfigureAwait(false);
            var review = Deserialize<FarnellOrderReviewResponse>(reviewJson);
            var grandTotal = ParseMoney(review?.GrandTotal) ?? 0m;
            var productsTotal = ParseMoney(review?.ProductsTotal);

            var submitJson = await orderingClient.PostOrderingAsync("order/order_submit",
                JsonConvert.SerializeObject(new FarnellOrderSubmitRequest { PoNumberId = request.ErpPoNumber }), jwt)
                .ConfigureAwait(false);
            var submitResponse = Deserialize<FarnellOrderSubmitResponse>(submitJson);
            if (string.IsNullOrEmpty(submitResponse?.OrderReference))
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "Farnell order_submit did not return an orderReference.");
            }

            return new SupplierOrderResult
            {
                Success = true,
                SupplierOrderNumber = submitResponse.OrderReference,
                Status = PurchaseOrderStatus.Acknowledged,
                OrderTotal = grandTotal > 0 ? grandTotal : request.Lines.Sum(l => l.Quantity * l.UnitPrice),
                Currency = request.Currency ?? "EUR",
                SubmittedAt = DateTime.UtcNow,
                Note = $"Verzending: {chosenMethod.ShippingMethodDesc} ({chosenMethod.ShippingMethodPrice})"
                    + (productsTotal.HasValue && grandTotal > 0 ? $"; artikelen {productsTotal.Value:0.00}, totaal {grandTotal:0.00}" : "")
            };
        }

        private static bool IsTrue(string value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

        internal static FarnellShippingMethodDto ChooseShippingMethod(IReadOnlyList<FarnellShippingMethodDto> methods) =>
            methods
                .Where(m => !string.IsNullOrEmpty(m.ShippingMethodId))
                .OrderBy(m => ParseMoney(m.ShippingMethodPrice).HasValue ? 0 : 1)
                .ThenBy(m => ParseMoney(m.ShippingMethodPrice) ?? decimal.MaxValue)
                .ThenBy(m => IsTrue(m.ShippingPreferredMethod) ? 0 : 1)
                .FirstOrDefault();

        /// <summary>"14.95", "14,95", "€ 14.95", "EUR 1,234.50" -> decimal; "Free"/"Gratis" -> 0; else null.</summary>
        internal static decimal? ParseMoney(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var t = text.Trim();
            if (t.IndexOf("free", StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf("gratis", StringComparison.OrdinalIgnoreCase) >= 0)
                return 0m;
            var digits = new string(t.Where(c => char.IsDigit(c) || c == '.' || c == ',' || c == '-').ToArray());
            if (digits.Length == 0) return null;
            var lastDot = digits.LastIndexOf('.');
            var lastComma = digits.LastIndexOf(',');
            // The separator that comes last is the decimal one; the other is thousands.
            if (lastComma > lastDot) digits = digits.Replace(".", "").Replace(',', '.');
            else digits = digits.Replace(",", "");
            return decimal.TryParse(digits, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? value : (decimal?)null;
        }

        /// <summary>
        /// Live list of the trade account's saved ship-to addresses — used by MainForm to build the
        /// picker it shows before calling ProcurementEngine.PlaceOrdersAsync (user request, 21 okt
        /// 2026: pick per order, not a stored default, "dit gaat bij Farnell wel eens fout"). In
        /// mock mode there is no real account to ask, so this returns a single synthetic entry —
        /// callers don't need their own mock/real branch, and MainForm's picker still "works"
        /// (effectively a no-op single choice) against a mock-mode Farnell.
        /// </summary>
        public async Task<IReadOnlyList<FarnellShipToAddress>> GetAvailableShipToAddressesAsync(IReadOnlyList<SupplierOrderRequestLine> lines = null)
        {
            if (_options.UseMockData)
            {
                return new List<FarnellShipToAddress>
                {
                    new FarnellShipToAddress { AddressId = "MOCK", NickName = "Mock default address (UseMockData=true)" }
                };
            }

            RequireHttpClient();
            if (!(_httpClient is IFarnellOrderingHttpClient orderingClient))
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "FarnellAdapter's ISupplierHttpClient does not support the Order API (expected a FarnellHttpClientWrapper).");
            }
            if (string.IsNullOrWhiteSpace(_options.AccountId))
            {
                throw new SupplierException(Code, SupplierErrorCode.AuthenticationError,
                    "Farnell Account ID (jullie Farnell-klantnummer) ontbreekt: vul het in via Settings > Suppliers > FARNELL > Edit Shipping Details... > Account ID, en log daarna opnieuw in.");
            }

            var jwt = await orderingClient.AuthenticateOrderingAsync(_options.AccountId).ConfigureAwait(false);

            // Farnell only gives the addresses with something in the cart (30 nov 2026, Leen: 404
            // ERR_MASHERY_NO_ORDER "Uw winkelwagen is momenteel leeg"). So the lines that will be
            // ordered go in first, and the cart is emptied again afterwards: the order itself starts
            // with an empty cart anyway (CreateRealOrderAsync). Nothing is in MAX yet at this point.
            var filled = false;
            if (lines != null && lines.Count > 0)
            {
                await ClearCartAsync(orderingClient, jwt).ConfigureAwait(false);
                filled = true;
                await orderingClient.PostOrderingAsync("cart/addItem", AddItemJson(lines), jwt).ConfigureAwait(false);
            }
            try
            {
                return await GetAvailableShipToAddressesViaAsync(orderingClient, jwt).ConfigureAwait(false);
            }
            finally
            {
                if (filled)
                {
                    try { await ClearCartAsync(orderingClient, jwt).ConfigureAwait(false); }
                    catch (SupplierException) { /* the next order clears it first anyway */ }
                }
            }
        }

        /// <summary>
        /// Empties the Farnell cart. An already empty cart is fine (30 nov 2026, Leen: "POST cart/clear
        /// returned 400: _ERR_ORDER_NOT_FOUND ... an order with that reference number does not exist";
        /// Farnell answers that, or ERR_MASHERY_NO_ORDER, when there is no cart yet).
        /// </summary>
        private static async Task ClearCartAsync(IFarnellOrderingHttpClient orderingClient, string jwt)
        {
            try
            {
                await orderingClient.PostOrderingAsync("cart/clear", null, jwt).ConfigureAwait(false);
            }
            catch (SupplierException ex) when (IsNoCartError(ex))
            {
                // Nothing to clear.
            }
        }

        // Also _ERR_MISSING_ORDERITEMS ("There are no order items for order ...", 30 nov 2026). Farnell has
        // several ways to say "nothing in it", so any 400/404 on clear counts as empty; a login or
        // server error (401/403/5xx) still stops the order.
        internal static bool IsNoCartError(SupplierException ex) =>
            ex.Message.IndexOf("returned 400", StringComparison.Ordinal) >= 0
            || ex.Message.IndexOf("returned 404", StringComparison.Ordinal) >= 0
            || ex.Message.IndexOf("ERR_ORDER_NOT_FOUND", StringComparison.OrdinalIgnoreCase) >= 0
            || ex.Message.IndexOf("ERR_MASHERY_NO_ORDER", StringComparison.OrdinalIgnoreCase) >= 0
            || ex.Message.IndexOf("ERR_MISSING_ORDERITEMS", StringComparison.OrdinalIgnoreCase) >= 0;

        private static string AddItemJson(IEnumerable<SupplierOrderRequestLine> lines) =>
            JsonConvert.SerializeObject(new FarnellAddCartItemRequest
            {
                OrderItem = lines.Select(l => new FarnellCartItemRequest
                {
                    Quantity = l.Quantity.ToString(),
                    Sku = l.SupplierPartNumber
                }).ToList()
            });

        private async Task<IReadOnlyList<FarnellShipToAddress>> GetAvailableShipToAddressesViaAsync(
            IFarnellOrderingHttpClient orderingClient, string jwt)
        {
            var json = await orderingClient.GetOrderingAsync("order/shipping_address", jwt).ConfigureAwait(false);
            var response = Deserialize<FarnellShippingAddressListResponse>(json);
            return (response?.Address ?? new List<FarnellShippingAddressDto>())
                .Select(a => new FarnellShipToAddress
                {
                    AddressId = a.AddressId,
                    NickName = a.NickName,
                    OrganizationName = a.OrganizationName,
                    Attention = a.Attention,
                    AddressLine1 = a.AddressLine1,
                    AddressLine2 = a.AddressLine2,
                    AddressLine3 = a.AddressLine3,
                    City = a.City,
                    PostalCode = a.PostalCode,
                    Region = a.Region,
                    Country = a.Country
                })
                .ToList();
        }

        public Task<Core.Models.SupplierOrderStatus> GetOrderStatusAsync(string supplierOrderNumber)
        {
            if (!_options.UseMockData)
            {
                throw new SupplierException(Code, SupplierErrorCode.UnknownError,
                    "Farnell real-mode order status is not implemented — see CreateOrderAsync.");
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
                    "Farnell real-mode order cancellation is not implemented — see CreateOrderAsync.");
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
                    "FarnellAdapter has UseMockData=false but no ISupplierHttpClient was supplied.");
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
                    "Could not parse Farnell API response: " + ex.Message + " Begin: " + (json == null ? "(leeg)" : json.Length > 150 ? json.Substring(0, 150) : json), ex);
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
