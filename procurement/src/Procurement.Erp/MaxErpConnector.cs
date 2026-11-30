using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NLog;
using Procurement.Core.Entities;
using Procurement.Core.Enums;
using Procurement.Core.Interfaces;
using Procurement.Core.Models;
using Procurement.Data.Repositories;

namespace Procurement.Erp
{
    /// <summary>
    /// IErpConnector backed by real MAX purchase orders (Order_Master/Part_Master, via
    /// MaxOrderRepository) instead of only the manually-entered test data from §8.1.
    ///
    /// GetOpenPurchaseRequestsAsync syncs MAX orders into this app's own PurchaseRequest/
    /// PurchaseRequestLine tables (insert-if-not-exists by ErpRequestNumber = Order_Master's
    /// order number) rather than returning them directly — everything downstream
    /// (ProcurementEngine, approval, order placement) already works entirely in terms of our own
    /// PurchaseRequest.Id, so syncing first keeps that unchanged instead of forking the workflow
    /// for a second "kind" of purchase request. The purely-informational MAX mirror fields (see
    /// ApplyDisplayOnlyFields) refresh on every sync for orders present in the current (filtered)
    /// query batch; RequestedQuantity/RequiredDate/MaxOrderStatus refresh for every still-open local
    /// request regardless of the current filter, and a request MAX no longer has at all is deleted
    /// locally — see ReconcileAgainstMaxAsync (user request, sep 2026: "MAX is altijd leidend").
    ///
    /// CreatePurchaseOrderAsync/ApplyOrderConfirmationAsync (spec §6 step 9) delegate to
    /// MockErpConnector (UseMockPurchaseOrders=true — this prototype's own PurchaseOrder tracking,
    /// the only mode exercised before oct 2026) or to MaxPurchaseOrderRepository, now the default
    /// (false) — see that class's comment for the still-open questions worth keeping in mind
    /// (AssignPRsToPO as a possibly-better alternative, FixVar/RoundType/IncOrdRev's exact meaning)
    /// while its real-mode behavior is still being verified against a live MAX administration.
    /// Either way, a local UniPro_Procurement_PurchaseOrder/
    /// PurchaseOrderLine row always gets created/updated — real mode additionally writes MAX's own
    /// Confirming/Reference/duedate fields once a confirmation comes back from the supplier.
    /// UpdatePurchaseOrderStatusAsync is a relic of the pre-confirmation-flow design (a plain
    /// status-text update MAX has no field for) — MockErpConnector still honors it for its own local
    /// status column, MaxPurchaseOrderRepository's implementation is a no-op.
    /// </summary>
    public class MaxErpConnector : IErpConnector
    {
        // Step timings of a Query (19 nov 2026: web Query seemed to hang); written by the web app's
        // log (Procurement.Web.<date>.log), a no-op on the desktop where NLog isn't configured.
        private static readonly Logger QueryLog = LogManager.GetLogger("Procurement.Query");
        private readonly PurchaseRequestRepository _purchaseRequestRepository;
        private readonly PurchaseOrderRepository _purchaseOrderRepository;
        private readonly MaxOrderRepository _maxOrderRepository;
        private readonly MaxVendorPartRepository _maxVendorPartRepository;
        private readonly SupplierRepository _supplierRepository;
        private readonly SupplierProductMappingRepository _supplierProductMappingRepository;
        private readonly MaxPurchaseOrderRepository _maxPurchaseOrderRepository;
        private readonly IAuditLogger _auditLogger;
        private readonly MockErpConnector _inner;

        /// <summary>MAX Order_Master.STATUS_10 values to include — "1" = Planned, "2" = Approved. Defaults to Approved only; the UI's status checkboxes update this.</summary>
        public HashSet<string> IncludedOrderStatuses { get; set; } = new HashSet<string> { "2" };

        /// <summary>
        /// Whether "Order plaatsen" writes to this app's own UniPro_Procurement_PurchaseOrder table (true)
        /// or a real MAX PO via MaxPurchaseOrderRepository.AddPODetail (false, the default since oct
        /// 2026 — see MaxPurchaseOrderRepository's class comment for the specific remaining open
        /// questions, e.g. AssignPRsToPO as a possibly-better alternative, FixVar/RoundType/
        /// IncOrdRev's exact meaning).
        ///
        /// There is no MAX test/sandbox company — real mode is being verified directly against the
        /// live administration instead, deliberately starting with manually-entered test requests
        /// (§8.1, "Nieuwe testaanvraag toevoegen") rather than real open PRs: those never get a
        /// PurchaseRequestLine.MaxLineNumber (only MaxOrderRepository's sync sets that, from a real
        /// Order_Master row), so MaxPurchaseOrderRepository's EnsurePurchaseRequisitionStillExistsAsync/
        /// RemoveOriginalOrder both no-op for them by construction (empty MaxLineNumber short-circuits
        /// both) — a real PO is still created for real (AddPODetail doesn't check MaxLineNumber at
        /// all), but nothing gets deleted out of MAX as a side effect of this still-being-verified
        /// code. Once that's confirmed solid, testing against a real, synced PR (where the delete
        /// step actually runs) is the natural next step — don't treat this flag alone as "fully
        /// verified" before that's happened too.
        /// </summary>
        public bool UseMockPurchaseOrders { get; set; } = false;

        /// <summary>Optional Order_Master.CURDUE_10 range — set from MainForm's "Due Date Range" group box (only applied when its Enable checkbox is checked).</summary>
        public DateTime? DueDateFilterStart { get; set; }
        public DateTime? DueDateFilterEnd { get; set; }

        /// <summary>Optional "Select By" range filter — set from MainForm's "Filter" group box.</summary>
        public MaxOrderRangeField? RangeFilterField { get; set; }
        public string RangeFilterStart { get; set; }
        public string RangeFilterEnd { get; set; }

        /// <summary>How many rows the *last* GetOpenPurchaseRequestsAsync call's MAX query itself returned, before any local merging — lets MainForm show this separately from the total row count shown, so a "the filter does nothing" report can be diagnosed without a debugger: if this number doesn't shrink when a filter is applied, the SQL-level filter (MaxOrderRepository) is the place to look; if it does shrink but the grid still shows more rows than that, the local-merge logic below is the place to look.</summary>
        public int LastMaxOrderCount { get; private set; }

        public MaxErpConnector(
            PurchaseRequestRepository purchaseRequestRepository,
            PurchaseOrderRepository purchaseOrderRepository,
            MaxOrderRepository maxOrderRepository,
            MaxVendorPartRepository maxVendorPartRepository,
            SupplierRepository supplierRepository,
            SupplierProductMappingRepository supplierProductMappingRepository,
            MaxPurchaseOrderRepository maxPurchaseOrderRepository,
            IAuditLogger auditLogger)
        {
            _purchaseRequestRepository = purchaseRequestRepository ?? throw new ArgumentNullException(nameof(purchaseRequestRepository));
            _purchaseOrderRepository = purchaseOrderRepository ?? throw new ArgumentNullException(nameof(purchaseOrderRepository));
            _maxOrderRepository = maxOrderRepository ?? throw new ArgumentNullException(nameof(maxOrderRepository));
            _maxVendorPartRepository = maxVendorPartRepository ?? throw new ArgumentNullException(nameof(maxVendorPartRepository));
            _supplierRepository = supplierRepository ?? throw new ArgumentNullException(nameof(supplierRepository));
            _supplierProductMappingRepository = supplierProductMappingRepository ?? throw new ArgumentNullException(nameof(supplierProductMappingRepository));
            _maxPurchaseOrderRepository = maxPurchaseOrderRepository ?? throw new ArgumentNullException(nameof(maxPurchaseOrderRepository));
            _auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
            _inner = new MockErpConnector(purchaseRequestRepository, purchaseOrderRepository);
        }

        public async Task<IReadOnlyList<PurchaseRequest>> GetOpenPurchaseRequestsAsync()
        {
            var filter = new MaxOrderQueryFilter
            {
                Statuses = IncludedOrderStatuses,
                DueDateStart = DueDateFilterStart,
                DueDateEnd = DueDateFilterEnd,
                RangeField = RangeFilterField,
                RangeStart = RangeFilterStart,
                RangeEnd = RangeFilterEnd
            };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            QueryLog.Info("Query: MAX-orders ophalen...");
            var maxOrders = await _maxOrderRepository.GetOpenOrdersAsync(filter);
            LastMaxOrderCount = maxOrders.Count;
            QueryLog.Info("Query: {0} MAX-orders opgehaald ({1} ms)", maxOrders.Count, clock.ElapsedMilliseconds);

            // One query for all existing requests and one save for all new ones (17 nov 2026), instead
            // of a lookup + a save per MAX order — the save per order also made EF re-scan every
            // tracked entity each time, so the sync slowed down quadratically with the batch size.
            var existingByOrderNumber = await _purchaseRequestRepository.GetAllByErpRequestNumberAsync();
            var newRequests = new List<PurchaseRequest>();

            foreach (var order in maxOrders)
            {
                var orderNumber = Truncate(order.OrderNumber, 50);
                if (orderNumber != null && existingByOrderNumber.TryGetValue(orderNumber, out var existing))
                {
                    // These fields were added after some requests were already synced (and the
                    // dedup-by-ErpRequestNumber above otherwise never revisits an existing row),
                    // so without this they'd stay blank forever for anything synced by an older
                    // build. They're purely a MAX mirror for display (MainForm's requests grid) —
                    // nothing in the sourcing/matching/approval logic reads them — so refreshing
                    // them from the latest MAX values on every sync is safe.
                    ApplyDisplayOnlyFields(existing, order);
                    continue;
                }

                // MAX's own data isn't guaranteed to fit our column lengths (e.g. VIEWER_01 isn't
                // reliably a clean manufacturer part number yet — see MaxOrder.ManufacturerPartNumber)
                // — truncate defensively so one oversized/dirty MAX row can't fail EF6 validation
                // and abort the whole sync for every other order in the batch.
                var request = new PurchaseRequest
                {
                    ErpRequestNumber = Truncate(order.OrderNumber, 50),
                    RequiredDate = order.DueDate,
                    Project = Truncate(order.Reference, 100),
                    MaxOrderStatus = Truncate(order.Status, 10),
                    Lines = new List<PurchaseRequestLine>
                    {
                        new PurchaseRequestLine
                        {
                            ErpArticleId = Truncate(order.PartId, 50),
                            ManufacturerPartNumber = Truncate(order.ManufacturerPartNumber, 100),
                            Description = Truncate(order.Description, 500),
                            RequestedQuantity = order.CurrentQty,
                            RequiredDate = order.DueDate,
                            PartType = Truncate(order.PartType, 10),
                            Revision = Truncate(order.Revision, 20),
                            Firm = order.Firm,
                            Cost = order.Cost,
                            CostConv = order.CostConv,
                            Customer = Truncate(order.Customer, 50),
                            StockId = Truncate(order.StockId, 50),
                            Desc1 = Truncate(order.Desc1, 250),
                            Desc2 = Truncate(order.Desc2, 250),
                            MaxLineNumber = Truncate(order.LineNumber, 10),
                            MaxDeliveryNumber = Truncate(order.DeliveryNumber, 10)
                        }
                    }
                };

                newRequests.Add(request);
                if (orderNumber != null)
                    existingByOrderNumber[orderNumber] = request; // guards against the same order twice in one batch
            }

            await _purchaseRequestRepository.SaveAsync();
            await _purchaseRequestRepository.AddRangeAsync(newRequests);
            QueryLog.Info("Query: {0} nieuwe aanvragen opgeslagen ({1} ms)", newRequests.Count, clock.ElapsedMilliseconds);
            await SyncVendorPartMappingsAsync(maxOrders);
            QueryLog.Info("Query: Part_Vendor-mapping gesynchroniseerd ({0} ms)", clock.ElapsedMilliseconds);
            await ReconcileAgainstMaxAsync(maxOrders);
            QueryLog.Info("Query: afgestemd met MAX ({0} ms)", clock.ElapsedMilliseconds);

            // GetOpenAsync() returns *every* still-open local request regardless of this call's
            // filter (statuses/Due Date range/Select By) — a request synced by an earlier,
            // unfiltered Query never disappears from local storage just because the current filter
            // no longer matches it. Without this, the Due Date Range / Filter group boxes would
            // visibly do nothing: the grid would keep showing everything ever synced.
            //
            // Manually added test requests should stay visible regardless of the current MAX
            // filter (they were never part of any MAX query result to begin with) — but that check
            // must NOT be "PurchaseRequest.MaxOrderStatus == null", which was the actual bug here:
            // MaxOrderStatus only gets (re)populated for a row when that row is present in the
            // *current* maxOrders batch (see ApplyDisplayOnlyFields above and the AddAsync branch
            // below) — so a MAX-sourced row synced before that column existed, which hasn't
            // happened to match a filtered Query since, still has MaxOrderStatus == null and would
            // incorrectly be treated as "manual, always show" — exactly the bypass that made every
            // filter look like it did nothing, and also why its Desc1/Desc2/etc. stayed blank (same
            // never-refreshed row). NewPurchaseRequestForm's "TEST-" ErpRequestNumber prefix is set
            // once at creation and never depends on being refreshed later, so it doesn't have this
            // problem.
            var matchedOrderNumbers = new HashSet<string>(maxOrders.Select(o => Truncate(o.OrderNumber, 50)));
            var openRequests = await _purchaseRequestRepository.GetOpenAsync();
            return openRequests
                .Where(r => IsManualTestRequest(r.ErpRequestNumber) || matchedOrderNumbers.Contains(r.ErpRequestNumber))
                .ToList();
        }

        private static bool IsManualTestRequest(string erpRequestNumber) =>
            !string.IsNullOrEmpty(erpRequestNumber) && erpRequestNumber.StartsWith("TEST-", StringComparison.Ordinal);

        /// <summary>
        /// MAX is leading (user request, sep 2026): on every Query, every still-open local request
        /// (GetOpenAsync — Ordered is excluded there by definition, so it never reaches this method;
        /// see PurchaseRequestRepository.DeleteAsync's own comment for why that matters) gets checked
        /// against MAX directly, independent of the current status/Due Date/Select By filter — a
        /// request that only happens not to match today's filter must not look "deleted" just because
        /// it's absent from this call's own (filtered) maxOrders batch.
        ///
        /// Still exists in MAX -> RequestedQuantity/RequiredDate (and MaxOrderStatus) are refreshed
        /// from MAX's live values, on both the request and its one line — these were never kept in
        /// sync after the first sync before this (see the class comment), same MVP gap the user asked
        /// to close.
        ///
        /// No longer exists in MAX -> deleted locally (PurchaseRequestRepository.DeleteAsync, which
        /// also removes any SupplierOffer/SupplierSelection/ApprovalRequest already built for it —
        /// exactly the WaitingApproval case this was asked for), logged to the audit trail first since
        /// the row itself won't be around afterward to explain why it's gone.
        ///
        /// Used to special-case MAX Order_Master.STATUS_10 "1" (Planned) orders — never delete those
        /// when missing, on the assumption that the nightly MRP run only renumbers them (new
        /// ORDNUM_10), never deletes them outright, so "missing under the old number" would prove
        /// nothing. The user corrected this (20 okt 2026): the nightly run genuinely deletes Status
        /// 1 orders, so a stale local copy must be cleaned up here exactly like any other — this
        /// exception is gone. GetByOrderNumbersAsync already queries MAX directly by order number,
        /// independent of the current Query's own status/Due Date/Select By filter, so "missing" here
        /// already means "MAX genuinely no longer has this order," not "fell outside today's filter."
        /// </summary>
        private async Task ReconcileAgainstMaxAsync(IReadOnlyList<MaxOrder> alreadyFetched)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var openRequests = await _purchaseRequestRepository.GetOpenAsync();
            var candidates = openRequests.Where(r => !IsManualTestRequest(r.ErpRequestNumber)).ToList();
            QueryLog.Info("Afstemmen: {0} open aanvragen geladen ({1} ms)", candidates.Count, clock.ElapsedMilliseconds);
            if (candidates.Count == 0) return;

            // Orders this Query just fetched from MAX are current already; only the open requests
            // outside the current filter are looked up again (19 nov 2026: looking up all 1716 again
            // with a 1716-value IN list was most of the 15 seconds this step took).
            var liveOrders = new Dictionary<string, MaxOrder>(StringComparer.OrdinalIgnoreCase);
            foreach (var order in alreadyFetched)
            {
                var number = Truncate(order.OrderNumber, 50);
                if (!string.IsNullOrEmpty(number)) liveOrders[number] = order;
            }
            var toLookUp = candidates.Select(r => r.ErpRequestNumber).Where(n => !string.IsNullOrEmpty(n) && !liveOrders.ContainsKey(n)).ToList();
            if (toLookUp.Count > 0)
            {
                foreach (var kv in await _maxOrderRepository.GetByOrderNumbersAsync(toLookUp))
                    liveOrders[kv.Key] = kv.Value;
            }
            QueryLog.Info("Afstemmen: {0} aanvragen buiten het filter opgezocht in MAX ({1} ms)", toLookUp.Count, clock.ElapsedMilliseconds);

            // Only rows whose MAX values really changed are written, in a few batched statements, and
            // the deletions in one go (30 nov 2026, Leen: Query took 60 s, 54.7 s of it here).
            var changed = new List<PurchaseRequest>();
            var deleted = new List<PurchaseRequest>();
            foreach (var request in candidates)
            {
                if (liveOrders.TryGetValue(request.ErpRequestNumber, out var liveOrder))
                {
                    var status = Truncate(liveOrder.Status, 10);
                    var line = request.Lines.FirstOrDefault();
                    var differs = request.RequiredDate != liveOrder.DueDate
                        || !string.Equals(request.MaxOrderStatus, status, StringComparison.Ordinal)
                        || (line != null && (line.RequestedQuantity != liveOrder.CurrentQty || line.RequiredDate != liveOrder.DueDate));
                    if (!differs) continue;

                    request.RequiredDate = liveOrder.DueDate;
                    request.MaxOrderStatus = status;
                    if (line != null)
                    {
                        line.RequestedQuantity = liveOrder.CurrentQty;
                        line.RequiredDate = liveOrder.DueDate;
                    }
                    changed.Add(request);
                    continue;
                }

                await _auditLogger.LogAsync("PurchaseRequest", request.Id.ToString(), "PURCHASE_REQUEST_DELETED_IN_MAX", "Success",
                    responsePayload: $"ErpRequestNumber={request.ErpRequestNumber}; WorkflowStatus={request.Status}; " +
                        $"ErpArticleId={request.Lines.FirstOrDefault()?.ErpArticleId}");
                deleted.Add(request);
            }
            QueryLog.Info("Afstemmen: {0} gewijzigd in MAX, {1} niet meer in MAX ({2} ms)", changed.Count, deleted.Count, clock.ElapsedMilliseconds);

            await _purchaseRequestRepository.SaveMaxRefreshAsync(changed);
            await _purchaseRequestRepository.DeleteRangeAsync(deleted);
            QueryLog.Info("Afstemmen: opgeslagen ({0} ms)", clock.ElapsedMilliseconds);
        }

        private static void ApplyDisplayOnlyFields(PurchaseRequest existing, MaxOrder order)
        {
            existing.MaxOrderStatus = Truncate(order.Status, 10);

            var line = existing.Lines.FirstOrDefault();
            if (line == null) return;

            line.PartType = Truncate(order.PartType, 10);
            line.Revision = Truncate(order.Revision, 20);
            line.Firm = order.Firm;
            line.Cost = order.Cost;
            line.CostConv = order.CostConv;
            line.Customer = Truncate(order.Customer, 50);
            line.StockId = Truncate(order.StockId, 50);
            line.Desc1 = Truncate(order.Desc1, 250);
            line.Desc2 = Truncate(order.Desc2, 250);
            // Description is Desc1+Desc2 joined at the time MAX was queried — refreshed here too
            // (unlike other workflow fields) so the padded-space bug fixed in MaxOrderRepository
            // actually clears for rows synced by an older build, instead of keeping the stale,
            // un-trimmed text forever.
            line.Description = Truncate(order.Description, 500);
            // Same reasoning applies to these two: a row synced before the trailing-period cleanup
            // (MaxOrderRepository.CleanCodeField) was added kept showing "5100565..." forever,
            // because ErpArticleId/ManufacturerPartNumber were originally treated as
            // "workflow-relevant, set once at creation" — but they're really just a MAX mirror same
            // as everything else in this method, so they belong here too.
            line.ErpArticleId = Truncate(order.PartId, 50);
            line.ManufacturerPartNumber = Truncate(order.ManufacturerPartNumber, 100);
            // LINNUM_10/DELNUM_10 are part of the PR's own MAX primary key, so they can't actually
            // change for an already-synced row — refreshed here anyway only to backfill rows synced
            // before these fields existed (same reasoning as the two fields above).
            line.MaxLineNumber = Truncate(order.LineNumber, 10);
            line.MaxDeliveryNumber = Truncate(order.DeliveryNumber, 10);
        }

        /// <summary>
        /// Seeds SupplierProductMapping with Verified confidence from MAX's own Part_Vendor
        /// cross-reference (known article-number -> supplier-part-code links maintained in MAX),
        /// so ProcurementEngine.ResolveOneMappingAsync can skip fuzzy adapter matching entirely for
        /// these lines instead of always falling back to manual approval (see
        /// MaxOrder.ManufacturerPartNumber's TODO). Scoped to only the parts in the current
        /// open-orders batch, and never overwrites an existing mapping — a manual correction made
        /// via the Supplier-mapping screen (§8.5) always wins over a re-sync.
        /// </summary>
        private async Task SyncVendorPartMappingsAsync(IReadOnlyList<MaxOrder> maxOrders)
        {
            var partIds = maxOrders.Select(o => o.PartId).Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList();
            if (partIds.Count == 0) return;

            var suppliers = await _supplierRepository.GetAllAsync();
            // Trimmed and case-insensitive, and a VendorId filled in twice doesn't crash the Query (24 nov 2026).
            var vendorIdToSupplierCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in suppliers.Where(s => !string.IsNullOrWhiteSpace(s.VendorId)))
                if (!vendorIdToSupplierCode.ContainsKey(s.VendorId.Trim()))
                    vendorIdToSupplierCode[s.VendorId.Trim()] = s.SupplierCode;
            if (vendorIdToSupplierCode.Count == 0)
            {
                QueryLog.Warn("Part_Vendor: geen enkele leverancier heeft een VendorId in Settings, dus geen koppelingen uit MAX.");
                return;
            }

            var vendorParts = await _maxVendorPartRepository.GetForPartsAsync(partIds);

            // Says which MAX vendors were skipped (24 nov 2026, Leen: a Part_Vendor record that never
            // showed up in Supplier Mapping): a VendorId missing or different in Settings.
            var unknownVendors = vendorParts
                .Where(v => !string.IsNullOrEmpty(v.VendorId) && !vendorIdToSupplierCode.ContainsKey(v.VendorId))
                .GroupBy(v => v.VendorId, StringComparer.OrdinalIgnoreCase)
                .Select(g => $"{g.Key} ({g.Count()}x)")
                .ToList();
            if (unknownVendors.Count > 0)
                QueryLog.Info("Part_Vendor: overgeslagen, VendorId niet in Settings: {0}", string.Join(", ", unknownVendors));

            // One query for the existing mappings and one save for the new ones (17 nov 2026).
            var existingKeys = await _supplierProductMappingRepository.GetExistingKeysAsync();
            var newMappings = new List<SupplierProductMapping>();

            // Two codes of one supplier for an article (24 nov 2026, Leen: Farnell full reel and re-reel)
            // become one mapping, so the base code goes first: a Farnell re-reel code ("...RL") isn't
            // always found on its own, and the other packagings are looked up from any code anyway.
            foreach (var vendorPart in vendorParts.OrderBy(v => v.VendorPart != null && v.VendorPart.EndsWith("RL", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
            {
                if (string.IsNullOrEmpty(vendorPart.VendorId) || !vendorIdToSupplierCode.TryGetValue(vendorPart.VendorId, out var supplierCode))
                    continue;

                var erpArticleId = Truncate(vendorPart.PartId, 50);
                if (string.IsNullOrEmpty(erpArticleId)) continue;
                // Add returns false when the key is already there: an existing mapping, or a second
                // Part_Vendor row for the same article and supplier in this batch.
                if (!existingKeys.Add(SupplierProductMappingRepository.Key(erpArticleId, supplierCode))) continue;

                newMappings.Add(new SupplierProductMapping
                {
                    ErpArticleId = erpArticleId,
                    SupplierCode = supplierCode,
                    SupplierPartNumber = Truncate(vendorPart.VendorPart, 100),
                    MatchConfidence = MatchConfidence.Verified
                });
            }

            await _supplierProductMappingRepository.AddRangeAsync(newMappings);
        }

        public Task<string> CreatePurchaseOrderAsync(PurchaseOrderDraft draft) => UseMockPurchaseOrders
            ? _inner.CreatePurchaseOrderAsync(draft)
            : CreateRealPurchaseOrderAsync(draft);

        /// <summary>
        /// Real-mode PO creation used to delegate to MaxPurchaseOrderRepository alone and stop
        /// there — which meant no local UniPro_Procurement_PurchaseOrder/PurchaseOrderLine row ever got
        /// created for a real order, unlike mock mode (_inner does that itself). That's a real bug,
        /// not just an omission: ProcurementEngine.PlaceSupplierPurchaseOrderAsync immediately does
        /// _purchaseOrderRepository.GetByErpPoNumberAsync(erpPoNumber) right after this returns and
        /// dereferences the result — a NullReferenceException on every real order placement, right
        /// after MAX has already accepted the real PO. Fixed by creating the same local tracking row
        /// mock mode creates, using the real ErpPoNumber/MaxLineNumber/MaxDeliveryNumber MAX handed
        /// back instead of a generated one.
        /// </summary>
        private async Task<string> CreateRealPurchaseOrderAsync(PurchaseOrderDraft draft)
        {
            var result = await _maxPurchaseOrderRepository.CreatePurchaseOrderAsync(draft);

            var order = new PurchaseOrder
            {
                ErpPoNumber = result.ErpPoNumber,
                SupplierCode = draft.SupplierCode,
                Currency = draft.Currency ?? "EUR",
                IdempotencyKey = draft.IdempotencyKey,
                // In MAX, not yet at the supplier (30 nov 2026): Submitted only once it is placed.
                Status = PurchaseOrderStatus.Created,
                OrderTotal = draft.Lines.Sum(l => l.LineTotal),
                Lines = draft.Lines.Select(l =>
                {
                    var lineResult = result.Lines.FirstOrDefault(r => r.PurchaseRequestLineId == l.PurchaseRequestLineId && r.SupplierPartNumber == l.SupplierPartNumber)
                        ?? result.Lines.FirstOrDefault(r => r.PurchaseRequestLineId == l.PurchaseRequestLineId);
                    return new PurchaseOrderLine
                    {
                        PurchaseRequestLineId = l.PurchaseRequestLineId,
                        SupplierPartNumber = l.SupplierPartNumber,
                        Quantity = l.Quantity,
                        UnitPrice = l.UnitPrice,
                        LineTotal = l.LineTotal,
                        MaxLineNumber = lineResult?.MaxLineNumber,
                        MaxDeliveryNumber = lineResult?.MaxDeliveryNumber
                    };
                }).ToList()
            };

            await _purchaseOrderRepository.AddAsync(order);
            return result.ErpPoNumber;
        }

        public Task UpdatePurchaseOrderStatusAsync(string erpPoNumber, string status) => UseMockPurchaseOrders
            ? _inner.UpdatePurchaseOrderStatusAsync(erpPoNumber, status)
            : _maxPurchaseOrderRepository.UpdateStatusAsync(erpPoNumber, status);

        /// <summary>Part_Master.COST_01 / CSTCNV_01 per piece (user, 16 nov 2026: "de prijs uit de PartMaster, dat is de waarheid").</summary>
        public Task<decimal?> GetPartCostAsync(string partId) => _maxOrderRepository.GetPartCostAsync(partId);

        public Task<ComponentClassification> GetComponentClassificationAsync(string partId) =>
            _maxOrderRepository.GetComponentClassificationAsync(partId);

        /// <summary>
        /// Local tracking (ConfirmedQuantity/ConfirmedUnitPrice/PurchaseOrderDelivery, PO status)
        /// always gets updated, same as mock mode — the real-mode-only extra step is writing MAX's
        /// own Confirming/Reference/duedate fields (MaxPurchaseOrderRepository.ApplyConfirmationAsync),
        /// which needs the just-updated local order (for SupplierOrderNumber/MaxLineNumber) so the
        /// local update runs first.
        /// </summary>
        public async Task ApplyOrderConfirmationAsync(PurchaseOrder order, SupplierOrderStatus supplierStatus)
        {
            if (order == null) throw new ArgumentNullException(nameof(order));
            await _purchaseOrderRepository.ApplyOrderConfirmationAsync(order.Id, supplierStatus);

            if (UseMockPurchaseOrders) return;

            var refreshed = await _purchaseOrderRepository.GetByIdAsync(order.Id);
            if (refreshed != null)
                await _maxPurchaseOrderRepository.ApplyConfirmationAsync(refreshed, supplierStatus);
        }

        public Task RecordSupplierOrderNumberAsync(PurchaseOrder order) => UseMockPurchaseOrders
            ? Task.CompletedTask
            : _maxPurchaseOrderRepository.RecordSupplierOrderNumberAsync(order);

        private static string Truncate(string value, int maxLength) =>
            string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value.Substring(0, maxLength);
    }
}
