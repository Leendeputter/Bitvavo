using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using Procurement.Core.BusinessLogic;
using Procurement.Core.Entities;
using Procurement.Core.Enums;
using Procurement.Core.Interfaces;
using Procurement.Core.Models;

namespace Procurement.Data.Repositories
{
    /// <summary>
    /// One repository for the merged PurchaseOrder entity — replaces what used to be
    /// PurchaseOrderRepository + SupplierOrderRepository (spec correction, aug 2026: a PO always has
    /// exactly one supplier, same as MAX's own PurchaseOrder concept — see PurchaseOrder.cs).
    /// </summary>
    public class PurchaseOrderRepository
    {
        private readonly ProcurementDbContext _context;
        private readonly ISessionContext _session;

        public PurchaseOrderRepository(ProcurementDbContext context, ISessionContext session)
        {
            _context = context;
            _session = session;
        }

        public Task<PurchaseOrder> AddAsync(PurchaseOrder order) => _context.RunGuardedAsync(async () =>
        {
            order.CompanyId = _session.CompanyId;
            _context.PurchaseOrders.Add(order);
            await _context.SaveChangesAsync();
            return order;
        });

        public Task<PurchaseOrder> GetByErpPoNumberAsync(string erpPoNumber) => _context.RunGuardedAsync(() =>
            _context.PurchaseOrders
                .Include(po => po.Lines)
                .FirstOrDefaultAsync(po => po.CompanyId == _session.CompanyId && po.ErpPoNumber == erpPoNumber));

        public Task<PurchaseOrder> GetByIdAsync(int id) => _context.RunGuardedAsync(() =>
            _context.PurchaseOrders
                .Include(po => po.Lines)
                .FirstOrDefaultAsync(po => po.CompanyId == _session.CompanyId && po.Id == id));

        /// <summary>Every PO for this company, most recent first — backs the global "Orders" overview (unlike GetByPurchaseRequestLineIdsAsync, not scoped to one purchase request). Deliveries eager-loaded too (unlike the other Get* methods here) since OrdersForm shows each line's EstimatedShipDate.</summary>
        public Task<IReadOnlyList<PurchaseOrder>> GetAllAsync() => _context.RunGuardedAsync(async () =>
        {
            IReadOnlyList<PurchaseOrder> result = await _context.PurchaseOrders
                .Include(po => po.Lines.Select(l => l.Deliveries))
                .Where(po => po.CompanyId == _session.CompanyId)
                .OrderByDescending(po => po.CreatedAt)
                .ToListAsync();
            return result;
        });

        /// <summary>POs relevant to a purchase request — found by joining on which of that request's line IDs ended up on a PurchaseOrderLine, since a PO can now span lines from several requests (grouped by supplier, not by request — see PurchaseOrder.cs).</summary>
        public Task<IReadOnlyList<PurchaseOrder>> GetByPurchaseRequestLineIdsAsync(IReadOnlyList<int> purchaseRequestLineIds) => _context.RunGuardedAsync(async () =>
        {
            IReadOnlyList<PurchaseOrder> result = await _context.PurchaseOrders
                .Include(po => po.Lines)
                .Where(po => po.CompanyId == _session.CompanyId && po.Lines.Any(l => purchaseRequestLineIds.Contains(l.PurchaseRequestLineId)))
                .ToListAsync();
            return result;
        });

        /// <summary>
        /// Whether a purchase request line has already been placed on a PO — used to exclude
        /// already-ordered lines from a new "Order plaatsen" batch (ProcurementEngine.PlaceOrdersAsync).
        /// Note: this goes true the moment the ERP PO row is created, before the supplier-side
        /// submission is attempted — if that submission then throws, the line still counts as
        /// ordered rather than being retried automatically here. That mirrors how the pre-merge
        /// order-placement path never retried a failed supplier submission either; a stuck PO is
        /// visible via Order Details (Status stays Created).
        /// </summary>
        public Task<bool> HasOrderForLineAsync(int purchaseRequestLineId) => _context.RunGuardedAsync(() =>
            _context.PurchaseOrderLines.AnyAsync(l => l.PurchaseRequestLineId == purchaseRequestLineId));

        public Task UpdateStatusByErpPoNumberAsync(string erpPoNumber, PurchaseOrderStatus status) => _context.RunGuardedAsync(async () =>
        {
            var order = await _context.PurchaseOrders.FirstOrDefaultAsync(po => po.ErpPoNumber == erpPoNumber);
            if (order == null) return;
            order.Status = status;
            await _context.SaveChangesAsync();
        });

        public Task UpdateStatusAsync(int id, PurchaseOrderStatus status, DateTime? confirmedAt = null) => _context.RunGuardedAsync(async () =>
        {
            var order = await _context.PurchaseOrders.FindAsync(id);
            if (order == null) return;
            order.Status = status;
            if (confirmedAt.HasValue) order.ConfirmedAt = confirmedAt;
            await _context.SaveChangesAsync();
        });

        /// <summary>Applies the result of adapter.CreateOrderAsync to the PO row created just before it (spec §10, now on PurchaseOrder itself).</summary>
        public Task ApplySupplierOrderResultAsync(int purchaseOrderId, SupplierOrderResult result) => _context.RunGuardedAsync(async () =>
        {
            var order = await _context.PurchaseOrders.FindAsync(purchaseOrderId);
            if (order == null) return;
            order.SupplierOrderNumber = result.SupplierOrderNumber;
            order.Status = result.Status;
            order.SubmittedAt = result.SubmittedAt;
            order.OrderTotal = result.OrderTotal;
            order.Currency = result.Currency;
            await _context.SaveChangesAsync();
        });

        /// <summary>POs that are in MAX but not yet at the supplier (status Created), for "Handmatig te bestellen" (30 nov 2026).</summary>
        public Task<IReadOnlyList<PurchaseOrder>> GetToOrderAsync() => _context.RunGuardedAsync(async () =>
        {
            IReadOnlyList<PurchaseOrder> result = await _context.PurchaseOrders
                .Include(po => po.Lines)
                .Where(po => po.CompanyId == _session.CompanyId && po.Status == PurchaseOrderStatus.Created)
                .OrderBy(po => po.SupplierCode).ThenBy(po => po.CreatedAt)
                .ToListAsync();
            return result;
        });

        /// <summary>The order method used for this PO and, when the API failed, why (30 nov 2026).</summary>
        public Task SetOrderMethodAsync(int id, OrderMethod method, string error) => _context.RunGuardedAsync(async () =>
        {
            var order = await _context.PurchaseOrders.FindAsync(id);
            if (order == null) return;
            order.OrderMethod = method;
            order.LastOrderError = error == null ? null : (error.Length > 1000 ? error.Substring(0, 1000) : error);
            await _context.SaveChangesAsync();
        });

        /// <summary>Placed at the supplier by hand (webshop or e-mail from MAX): Submitted with the supplier's order number.</summary>
        public Task MarkPlacedAsync(int id, string supplierOrderNumber, DateTime? confirmedDeliveryDate) => _context.RunGuardedAsync(async () =>
        {
            var order = await _context.PurchaseOrders.FindAsync(id);
            if (order == null) return;
            order.SupplierOrderNumber = supplierOrderNumber;
            order.ConfirmedDeliveryDate = confirmedDeliveryDate;
            order.Status = PurchaseOrderStatus.Submitted;
            order.SubmittedAt = DateTime.UtcNow;
            order.LastOrderError = null;
            await _context.SaveChangesAsync();
        });

        /// <summary>Running per-year sequence number used in the idempotency key format PROC-{jaar}-{volgnummer}-{SUPPLIERCODE} (spec §10).</summary>
        public Task<int> GetNextSequenceForYearAsync(int year) => _context.RunGuardedAsync(async () =>
        {
            var count = await _context.PurchaseOrders.CountAsync(o => o.CreatedAt.Year == year);
            return count + 1;
        });

        /// <summary>Every PO not yet in a terminal or fully-confirmed state, for suppliers whose adapter actually got Ordering submitted (SupplierOrderNumber set) — used by ProcurementEngine.ProcessOrderConfirmationsAsync to know what's worth checking with the supplier.</summary>
        public Task<IReadOnlyList<PurchaseOrder>> GetAwaitingConfirmationAsync() => _context.RunGuardedAsync(async () =>
        {
            var openStatuses = new[] { PurchaseOrderStatus.Submitted, PurchaseOrderStatus.Acknowledged, PurchaseOrderStatus.PartiallyConfirmed };
            IReadOnlyList<PurchaseOrder> result = await _context.PurchaseOrders
                .Include(po => po.Lines)
                .Where(po => po.CompanyId == _session.CompanyId && openStatuses.Contains(po.Status) && po.SupplierOrderNumber != null)
                .ToListAsync();
            return result;
        });

        /// <summary>
        /// Local-only half of applying a supplier order-status/confirmation (used by both
        /// MockErpConnector and MaxErpConnector — the real-mode-only MAX field write is a separate
        /// step, MaxPurchaseOrderRepository.ApplyConfirmationAsync). Matches status lines to
        /// PurchaseOrderLines by SupplierPartNumber; a line the supplier didn't mention just keeps
        /// its previous confirmation data untouched rather than being cleared.
        /// </summary>
        public Task ApplyOrderConfirmationAsync(int purchaseOrderId, SupplierOrderStatus status) => _context.RunGuardedAsync(async () =>
        {
            var order = await _context.PurchaseOrders
                .Include(po => po.Lines.Select(l => l.Deliveries))
                .FirstOrDefaultAsync(po => po.Id == purchaseOrderId);
            if (order == null || status == null) return;

            foreach (var line in order.Lines)
            {
                var statusLine = OrderBundler.ConfirmationForLine(status, order.Lines, line);
                if (statusLine == null) continue;

                line.ConfirmedQuantity = statusLine.ConfirmedQuantity;
                if (statusLine.ConfirmedUnitPrice.HasValue) line.ConfirmedUnitPrice = statusLine.ConfirmedUnitPrice;

                if (statusLine.EstimatedShipDate.HasValue)
                {
                    var delivery = line.Deliveries.FirstOrDefault();
                    if (delivery == null)
                    {
                        delivery = new PurchaseOrderDelivery { PurchaseOrderLineId = line.Id, Quantity = statusLine.ConfirmedQuantity };
                        _context.PurchaseOrderDeliveries.Add(delivery);
                    }
                    delivery.EstimatedShipDate = statusLine.EstimatedShipDate;
                }
            }

            order.Status = status.Status;
            if (status.ConfirmedAt.HasValue) order.ConfirmedAt = status.ConfirmedAt;

            await _context.SaveChangesAsync();
        });
    }
}
