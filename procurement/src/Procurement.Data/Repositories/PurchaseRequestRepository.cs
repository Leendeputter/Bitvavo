using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.SqlClient;
using System.Text;
using System.Linq;
using System.Threading.Tasks;
using Procurement.Core.Entities;
using Procurement.Core.Enums;
using Procurement.Core.Interfaces;

namespace Procurement.Data.Repositories
{
    public class PurchaseRequestRepository
    {
        private readonly ProcurementDbContext _context;
        private readonly ISessionContext _session;

        public PurchaseRequestRepository(ProcurementDbContext context, ISessionContext session)
        {
            _context = context;
            _session = session;
        }

        public Task<IReadOnlyList<PurchaseRequest>> GetOpenAsync() => _context.RunGuardedAsync(async () =>
        {
            var openStatuses = new[]
            {
                PurchaseRequestStatus.Pending,
                PurchaseRequestStatus.Sourcing,
                PurchaseRequestStatus.WaitingApproval,
                PurchaseRequestStatus.ReadyToOrder,
                // Exception is a failed sourcing attempt (e.g. a transient supplier API error), not
                // a resolved request — it needs to stay visible/selectable so the existing "worth
                // retrying" re-sourcing path (see MainForm.SourceRequestsAsync) is actually reachable.
                // Only Ordered means the request is genuinely done.
                PurchaseRequestStatus.Exception
            };

            IReadOnlyList<PurchaseRequest> result = await _context.PurchaseRequests
                .Include(pr => pr.Lines)
                .Where(pr => pr.CompanyId == _session.CompanyId && openStatuses.Contains(pr.Status))
                .OrderBy(pr => pr.Priority).ThenBy(pr => pr.RequestDate)
                .ToListAsync();
            return result;
        });

        public Task<IReadOnlyList<PurchaseRequest>> GetAllAsync() => _context.RunGuardedAsync(async () =>
        {
            IReadOnlyList<PurchaseRequest> result = await _context.PurchaseRequests
                .Include(pr => pr.Lines)
                .Where(pr => pr.CompanyId == _session.CompanyId)
                .OrderByDescending(pr => pr.RequestDate)
                .ToListAsync();
            return result;
        });

        public Task<PurchaseRequest> GetByIdAsync(int id) => _context.RunGuardedAsync(() =>
            _context.PurchaseRequests
                .Include(pr => pr.Lines)
                .FirstOrDefaultAsync(pr => pr.Id == id && pr.CompanyId == _session.CompanyId));

        /// <summary>Used to dedup when syncing an external feed (e.g. MaxErpConnector) — avoids re-inserting a request that's already been synced for this company.</summary>
        public Task<PurchaseRequest> FindByErpRequestNumberAsync(string erpRequestNumber) => _context.RunGuardedAsync(() =>
            _context.PurchaseRequests
                .Include(pr => pr.Lines)
                .FirstOrDefaultAsync(pr => pr.CompanyId == _session.CompanyId && pr.ErpRequestNumber == erpRequestNumber));

        /// <summary>PurchaseRequestLine has no repository of its own — used by MaxPurchaseOrderRepository to resolve MAX-native fields (ErpArticleId, StockId, MaxLineNumber/MaxDeliveryNumber, ...) for a line that only carries PurchaseRequestLineId on its PurchaseOrderDraftLine. Eager-loads PurchaseRequest since MaxPurchaseOrderRepository also needs its ErpRequestNumber (Order_Master.ORDNUM_10) for the original PR's composite key.</summary>
        public Task<PurchaseRequestLine> GetLineByIdAsync(int purchaseRequestLineId) => _context.RunGuardedAsync(() =>
            _context.PurchaseRequestLines
                .Include(l => l.PurchaseRequest)
                .FirstOrDefaultAsync(l => l.PurchaseRequest.CompanyId == _session.CompanyId && l.Id == purchaseRequestLineId));

        /// <summary>
        /// Sourcing per article (user decision, 18 nov 2026): every line of this article that is still
        /// open for sourcing (request not ReadyToOrder/Ordered, no selection, not on a PO), with its
        /// request, earliest required date first.
        /// </summary>
        public Task<IReadOnlyList<PurchaseRequestLine>> GetOpenLinesForArticleAsync(string erpArticleId) => _context.RunGuardedAsync(async () =>
        {
            var statuses = new[]
            {
                PurchaseRequestStatus.Pending,
                PurchaseRequestStatus.Sourcing,
                PurchaseRequestStatus.WaitingApproval,
                PurchaseRequestStatus.Exception
            };

            IReadOnlyList<PurchaseRequestLine> result = await _context.PurchaseRequestLines
                .Include(l => l.PurchaseRequest)
                .Where(l => l.ErpArticleId == erpArticleId
                            && l.PurchaseRequest.CompanyId == _session.CompanyId
                            && statuses.Contains(l.PurchaseRequest.Status)
                            && !_context.SupplierSelections.Any(s => s.PurchaseRequestLineId == l.Id)
                            && !_context.PurchaseOrderLines.Any(o => o.PurchaseRequestLineId == l.Id))
                .OrderBy(l => l.RequiredDate ?? System.DateTime.MaxValue)
                .ThenBy(l => l.Id)
                .ToListAsync();
            return result;
        });

        /// <summary>
        /// Every request of this company (with lines), keyed by ErpRequestNumber — one query instead of
        /// one FindByErpRequestNumberAsync per MAX order (17 nov 2026: "Fetch Orders from MAX" was slow
        /// because it did a separate lookup, and a separate save, for every order in the batch).
        /// </summary>
        public Task<Dictionary<string, PurchaseRequest>> GetAllByErpRequestNumberAsync() => _context.RunGuardedAsync(async () =>
        {
            var all = await _context.PurchaseRequests
                .Include(pr => pr.Lines)
                .Where(pr => pr.CompanyId == _session.CompanyId && pr.ErpRequestNumber != null)
                .ToListAsync();
            return all
                .GroupBy(pr => pr.ErpRequestNumber)
                .ToDictionary(g => g.Key, g => g.OrderBy(pr => pr.Id).First());
        });

        /// <summary>Adds several requests with a single SaveChanges.</summary>
        public Task AddRangeAsync(IReadOnlyCollection<PurchaseRequest> requests) => _context.RunGuardedAsync(async () =>
        {
            if (requests.Count == 0) return;
            foreach (var request in requests)
                request.CompanyId = _session.CompanyId;
            _context.PurchaseRequests.AddRange(requests);
            await _context.SaveChangesAsync();
        });

        public Task<PurchaseRequest> AddAsync(PurchaseRequest request) => _context.RunGuardedAsync(async () =>
        {
            request.CompanyId = _session.CompanyId;
            _context.PurchaseRequests.Add(request);
            await _context.SaveChangesAsync();
            return request;
        });

        public Task UpdateStatusAsync(int purchaseRequestId, PurchaseRequestStatus status) => _context.RunGuardedAsync(async () =>
        {
            var request = await _context.PurchaseRequests.FindAsync(purchaseRequestId);
            if (request == null || request.CompanyId != _session.CompanyId) return;
            request.Status = status;
            await _context.SaveChangesAsync();
        });

        /// <summary>Flushes pending changes on entities already tracked by this context (e.g. a PurchaseRequest/Lines instance returned earlier by FindByErpRequestNumberAsync and mutated in place) — used by MaxErpConnector to refresh display-only MAX fields on an already-synced request without re-fetching it.</summary>
        public Task SaveAsync() => _context.RunGuardedAsync(async () => { await _context.SaveChangesAsync(); });

        /// <summary>
        /// Writes MAX's live RequiredDate/MaxOrderStatus/RequestedQuantity for many requests in a few
        /// batched UPDATE statements instead of one EF UPDATE per row (30 nov 2026, Leen: Query took
        /// 60 s, 54.7 s of it in "Afstemmen: opgeslagen" for 2042 open requests). The entities were
        /// already changed in memory by the caller; afterwards they are marked unchanged, so a later
        /// SaveChanges doesn't write them a second time.
        /// </summary>
        public Task SaveMaxRefreshAsync(IReadOnlyList<PurchaseRequest> changed) => _context.RunGuardedAsync(async () =>
        {
            if (changed.Count == 0) return;
            const int rowsPerBatch = 300; // 6 parameters a row, SQL Server allows 2100 per command
            var stateManager = ((IObjectContextAdapter)_context).ObjectContext.ObjectStateManager;
            // Snapshot tracking: the in-memory changes only show up as Modified after this.
            _context.ChangeTracker.DetectChanges();

            for (var start = 0; start < changed.Count; start += rowsPerBatch)
            {
                var batch = changed.Skip(start).Take(rowsPerBatch).ToList();
                var sql = new StringBuilder("DECLARE @t TABLE (Id int PRIMARY KEY, LineId int NULL, Due datetime2 NULL, St nvarchar(10) NULL, Qty int NULL);\n");
                var parameters = new List<object>();
                for (var i = 0; i < batch.Count; i++)
                {
                    var request = batch[i];
                    var line = request.Lines.FirstOrDefault();
                    sql.Append($"INSERT INTO @t VALUES (@i{i}, @l{i}, @d{i}, @s{i}, @q{i});\n");
                    parameters.Add(new SqlParameter($"@i{i}", request.Id));
                    parameters.Add(new SqlParameter($"@l{i}", (object)line?.Id ?? DBNull.Value));
                    parameters.Add(new SqlParameter($"@d{i}", System.Data.SqlDbType.DateTime2) { Value = (object)request.RequiredDate ?? DBNull.Value });
                    parameters.Add(new SqlParameter($"@s{i}", System.Data.SqlDbType.NVarChar, 10) { Value = (object)request.MaxOrderStatus ?? DBNull.Value });
                    parameters.Add(new SqlParameter($"@q{i}", (object)line?.RequestedQuantity ?? DBNull.Value));
                }
                sql.Append("UPDATE pr SET RequiredDate = t.Due, MaxOrderStatus = t.St FROM dbo.UniPro_Procurement_PurchaseRequest pr JOIN @t t ON t.Id = pr.Id;\n");
                sql.Append("UPDATE l SET RequiredDate = t.Due, RequestedQuantity = t.Qty FROM dbo.UniPro_Procurement_PurchaseRequestLine l JOIN @t t ON t.LineId = l.Id;");
                await _context.Database.ExecuteSqlCommandAsync(sql.ToString(), parameters.ToArray());

                foreach (var request in batch)
                {
                    AcceptChanges(stateManager, request);
                    foreach (var line in request.Lines) AcceptChanges(stateManager, line);
                }
            }
        });

        private static void AcceptChanges(System.Data.Entity.Core.Objects.ObjectStateManager stateManager, object entity)
        {
            if (stateManager.TryGetObjectStateEntry(entity, out var entry) && entry.State == EntityState.Modified)
                entry.AcceptChanges();
        }

        /// <summary>
        /// DeleteAsync for many requests with one query per table and one SaveChanges (30 nov 2026),
        /// instead of three queries and a SaveChanges for each request.
        /// </summary>
        public Task DeleteRangeAsync(IReadOnlyList<PurchaseRequest> requests) => _context.RunGuardedAsync(async () =>
        {
            if (requests.Count == 0) return;
            const int requestsPerChunk = 1000; // keeps the IN lists well under SQL Server's parameter limit
            for (var start = 0; start < requests.Count; start += requestsPerChunk)
            {
                var chunk = requests.Skip(start).Take(requestsPerChunk).ToList();
                var lineIds = chunk.SelectMany(r => r.Lines).Select(l => l.Id).ToList();

                var approvals = await _context.ApprovalRequests.Where(a => lineIds.Contains(a.PurchaseRequestLineId)).ToListAsync();
                var selections = await _context.SupplierSelections.Where(s => lineIds.Contains(s.PurchaseRequestLineId)).ToListAsync();
                var offers = await _context.SupplierOffers.Where(o => lineIds.Contains(o.PurchaseRequestLineId)).ToListAsync();

                _context.ApprovalRequests.RemoveRange(approvals);
                _context.SupplierSelections.RemoveRange(selections);
                _context.SupplierOffers.RemoveRange(offers);
                _context.PurchaseRequestLines.RemoveRange(chunk.SelectMany(r => r.Lines).ToList());
                _context.PurchaseRequests.RemoveRange(chunk);
            }
            await _context.SaveChangesAsync();
        });

        /// <summary>
        /// Hard-deletes a purchase request and everything sourcing/approval ever attached to any of
        /// its lines (ApprovalRequest, SupplierSelection, SupplierOffer — in that order, none of
        /// which cascade at the DB level: every one of those FKs is deliberately
        /// WillCascadeOnDelete(false), so a bare PurchaseRequests.Remove would just throw a
        /// constraint violation once a line has been sourced/approved), then the lines, then the
        /// request itself. Used by MaxErpConnector when a Query confirms the source MAX PR no longer
        /// exists (MAX is leading) — never call this for a request whose workflow Status is Ordered:
        /// that PR was deliberately removed from MAX by this app's own order-placement step, so its
        /// local PurchaseOrder/PurchaseOrderLine history must be kept, not purged along with it.
        /// </summary>
        public Task DeleteAsync(PurchaseRequest request) => _context.RunGuardedAsync(async () =>
        {
            var lineIds = request.Lines.Select(l => l.Id).ToList();

            var approvals = await _context.ApprovalRequests.Where(a => lineIds.Contains(a.PurchaseRequestLineId)).ToListAsync();
            var selections = await _context.SupplierSelections.Where(s => lineIds.Contains(s.PurchaseRequestLineId)).ToListAsync();
            var offers = await _context.SupplierOffers.Where(o => lineIds.Contains(o.PurchaseRequestLineId)).ToListAsync();

            _context.ApprovalRequests.RemoveRange(approvals);
            _context.SupplierSelections.RemoveRange(selections);
            _context.SupplierOffers.RemoveRange(offers);
            _context.PurchaseRequestLines.RemoveRange(request.Lines);
            _context.PurchaseRequests.Remove(request);

            await _context.SaveChangesAsync();
        });
    }
}
