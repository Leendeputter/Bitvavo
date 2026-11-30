using System.Linq;
using System.Threading.Tasks;
using Procurement.Core.Interfaces;
using Procurement.Core.Enums;
using Procurement.Core.Exceptions;
using Procurement.Core.Models;
using Procurement.Suppliers.TME;
using Xunit;

namespace Procurement.Tests.Suppliers
{
    public class TmeAdapterTests
    {
        private static TmeAdapter BuildAdapter() => new TmeAdapter(new TmeOptions { UseMockData = true });

        [Fact]
        public async Task SearchProducts_ExamplePart_ReturnsExactMatch()
        {
            var adapter = BuildAdapter();

            var results = await adapter.SearchProductsAsync(new ProductSearchRequest
            {
                Manufacturer = TmeMockDataProvider.ExampleManufacturer,
                ManufacturerPartNumber = TmeMockDataProvider.ExampleMpn,
                Quantity = 12000
            });

            var product = Assert.Single(results);
            Assert.Equal(MatchConfidence.Exact, product.MatchConfidence);
            Assert.Equal("TME-CRCW060310K0FKEA", product.SupplierPartNumber);
        }

        [Fact]
        public async Task GetPricing_ExamplePart_ReturnsFixedMockPrice()
        {
            var adapter = BuildAdapter();

            var pricing = await adapter.GetPricingAsync("TME-CRCW060310K0FKEA", 12000);

            Assert.Equal(0.118m, pricing.UnitPrice);
            Assert.Equal(3000, pricing.OrderMultiple);
        }

        [Fact]
        public async Task CreateOrder_SameIdempotencyKeyTwice_ReturnsSameOrderNumber()
        {
            var adapter = BuildAdapter();
            var idempotencyKey = "PROC-2026-000001-TME";
            var request = new SupplierOrderRequest
            {
                SupplierCode = "TME",
                ErpPoNumber = "PO-TEST-1",
                Currency = "EUR",
                Lines = { new SupplierOrderRequestLine { SupplierPartNumber = "TME-CRCW060310K0FKEA", Quantity = 3000, UnitPrice = 0.118m } }
            };

            var first = await adapter.CreateOrderAsync(request, idempotencyKey);
            var second = await adapter.CreateOrderAsync(request, idempotencyKey);

            Assert.Equal(first.SupplierOrderNumber, second.SupplierOrderNumber);
        }

        [Fact]
        public async Task RealMode_Ordering_ThrowsInsteadOfPlacingRealOrder()
        {
            var adapter = new TmeAdapter(new TmeOptions { UseMockData = false });
            var request = new SupplierOrderRequest
            {
                SupplierCode = "TME",
                ErpPoNumber = "PO-TEST-2",
                Currency = "EUR",
                Lines = { new SupplierOrderRequestLine { SupplierPartNumber = "TME-CRCW060310K0FKEA", Quantity = 1, UnitPrice = 0.118m } }
            };

            var ex = await Assert.ThrowsAsync<SupplierException>(() => adapter.CreateOrderAsync(request, "PROC-2026-000003-TME"));

            Assert.Equal("TME", ex.SupplierCode);
        }

        // Real TME API v2 products/data answer for BAT-CR2032/VA (Leen's sourcing log, 30 nov 2026).
        private class FakeTmeHttp : ISupplierHttpClient
        {
            private const string Data = "{\"status\":\"OK\",\"data\":{\"elements\":[{\"stock_quantity\":39239,\"symbol\":\"BAT-CR2032/VA\",\"unit\":{\"id\":\"ST\",\"short_name\":\"pcs\"},\"prices\":{\"elements\":[{\"amount\":20,\"price\":0.363,\"special\":false},{\"amount\":60,\"price\":0.319,\"special\":false},{\"amount\":200,\"price\":0.285,\"special\":false},{\"amount\":800,\"price\":0.246,\"special\":false}],\"tax\":{\"type\":\"VAT\",\"rate\":21.0},\"currency\":\"EUR\",\"type\":\"NET\"},\"deliveries\":null}]}}";
            private const string Product = "{\"status\":\"OK\",\"data\":{\"elements\":[{\"symbol\":\"BAT-CR2032/VA\",\"original_symbol\":\"6032 101 501\",\"producer\":\"VARTA MICROBATTERY\",\"min_amount\":20,\"multiples\":20}]}}";

            public string LastUrl { get; private set; }

            public Task<string> GetAsync(string relativeUrl)
            {
                LastUrl = relativeUrl;
                return Task.FromResult(relativeUrl.StartsWith("products/data") ? Data : Product);
            }

            public Task<string> PostAsync(string relativeUrl, string jsonBody) => throw new System.NotSupportedException();
        }

        [Fact]
        public async Task GetPackagingOptions_RealMode_ReadsStockAndPricesOfTheV2Answer()
        {
            var http = new FakeTmeHttp();
            var adapter = new TmeAdapter(new TmeOptions { UseMockData = false }, http);

            // On a Dutch Windows 0.363 was read as 363 (30 nov 2026).
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("nl-NL");
            SupplierPackagingOption option;
            try
            {
                option = Assert.Single(await adapter.GetPackagingOptionsAsync("bat-cr2032/VA", 20));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = culture;
            }

            Assert.Contains("BAT-CR2032%2FVA", http.LastUrl);
            Assert.Equal(39239, option.AvailableQuantity);
            Assert.Equal(4, option.PriceBreaks.Count);
            Assert.Equal(0.363m, option.PriceBreaks.First().UnitPrice);
            Assert.Equal(20, option.PriceBreaks.First().BreakQuantity);
        }
    }
}
