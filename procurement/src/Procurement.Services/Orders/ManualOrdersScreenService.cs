using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Procurement.Core.Enums;

namespace Procurement.Services.Orders
{
    /// <summary>One PO on "Handmatig te bestellen": in MAX, not yet at the supplier.</summary>
    public class ManualOrderRow
    {
        public int Id { get; set; }
        public string Supplier { get; set; }
        public string ErpPoNumber { get; set; }
        public string OrderMethod { get; set; }
        public DateTime CreatedAt { get; set; }
        public int Lines { get; set; }
        public decimal OrderTotal { get; set; }
        public string Currency { get; set; }
        /// <summary>Why the API order failed, or what to do.</summary>
        public string Note { get; set; }
        public string WebshopUrl { get; set; }
    }

    /// <summary>The upload file for a supplier's webshop.</summary>
    public class UploadFile
    {
        public string FileName { get; set; }
        public string Content { get; set; }
    }

    /// <summary>
    /// "Handmatig te bestellen" (30 nov 2026, approved outline "Opzet: bestelmethode per leverancier"):
    /// every PO that is in MAX but not yet placed at the supplier (status Created), with what Leen does
    /// per order method: webshop (upload file + link), e-mail (send the PO from MAX), or an API order
    /// that failed. "Geplaatst" records the supplier's order number (and confirmed date) and writes it
    /// to MAX; "Annuleren" marks the PO as not ordered. Shared by the web app and the desktop.
    /// </summary>
    public class ManualOrdersScreenService
    {
        private readonly ProcurementServices _services;

        public ManualOrdersScreenService(ProcurementServices services)
        {
            _services = services ?? throw new ArgumentNullException(nameof(services));
        }

        public bool OrderingEnabled => _services.OrderingEnabled;

        public async Task<IReadOnlyList<ManualOrderRow>> GetOrdersAsync()
        {
            var orders = await _services.PurchaseOrderRepository.GetToOrderAsync();
            var suppliers = (await _services.SupplierRepository.GetAllAsync())
                .ToDictionary(s => s.SupplierCode, StringComparer.OrdinalIgnoreCase);

            return orders.Select(po =>
            {
                suppliers.TryGetValue(po.SupplierCode, out var supplier);
                var method = po.OrderMethod ?? supplier?.OrderMethod ?? OrderMethods.DefaultFor(po.SupplierCode);
                return new ManualOrderRow
                {
                    Id = po.Id,
                    Supplier = po.SupplierCode,
                    ErpPoNumber = po.ErpPoNumber,
                    OrderMethod = method.ToString(),
                    CreatedAt = po.CreatedAt,
                    Lines = po.Lines.Count,
                    OrderTotal = po.OrderTotal,
                    Currency = po.Currency,
                    Note = po.LastOrderError ?? NoteFor(method),
                    WebshopUrl = supplier?.OrderWebshopUrl
                };
            }).ToList();
        }

        private static string NoteFor(OrderMethod method)
        {
            switch (method)
            {
                case OrderMethod.Webshop: return "Upload het bestand in de webshop en vul daarna het ordernummer in.";
                case OrderMethod.Email: return "Verstuur de inkooporder vanuit MAX en vul daarna het ordernummer in.";
                default: return null;
            }
        }

        /// <summary>
        /// The webshop upload file of one PO: one line per supplier part number, "symbol;quantity"
        /// (TME: "separate a product's symbol from its quantity by means of one of the following
        /// characters: comma, semicolon, tabulation or space. Each product must be put in a separate line.").
        /// </summary>
        public async Task<UploadFile> GetUploadFileAsync(int purchaseOrderId)
        {
            var order = await _services.PurchaseOrderRepository.GetByIdAsync(purchaseOrderId)
                ?? throw new InvalidOperationException("Deze order bestaat niet meer.");
            var content = new StringBuilder();
            foreach (var part in order.Lines.GroupBy(l => (l.SupplierPartNumber ?? string.Empty).Trim()).Where(g => g.Key.Length > 0))
                content.Append(part.Key).Append(';').Append(part.Sum(l => l.Quantity)).Append("\r\n");
            return new UploadFile
            {
                FileName = $"{order.SupplierCode}-{order.ErpPoNumber}.csv".Replace(' ', '_'),
                Content = content.ToString()
            };
        }

        public Task MarkPlacedAsync(int purchaseOrderId, string supplierOrderNumber, DateTime? confirmedDeliveryDate) =>
            _services.Engine.MarkPlacedManuallyAsync(purchaseOrderId, supplierOrderNumber, confirmedDeliveryDate, _services.Session.UserName);

        public Task CancelAsync(int purchaseOrderId) =>
            _services.Engine.CancelManualOrderAsync(purchaseOrderId, _services.Session.UserName);
    }
}
