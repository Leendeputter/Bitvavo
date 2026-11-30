using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Procurement.Core.BusinessLogic;
using Procurement.Core.Entities;
using Procurement.Core.Enums;
using Procurement.Core.Exceptions;
using Procurement.Core.Interfaces;
using Procurement.Core.Models;
using Procurement.Data.Repositories;

namespace Procurement.Engine
{
    public enum LineOutcome
    {
        /// <summary>Line has a SupplierSelection — sourced and either auto-approved or already handled. Placing the actual order is a separate, later step (ProcurementEngine.PlaceOrdersAsync) — spec correction, aug 2026.</summary>
        Selected,
        PendingApproval,
        Exception
    }

    /// <summary>
    /// Orchestrates the fase 1 workflow from spec §6: Purchase Request → Sourcing → Selectie →
    /// ERP PO → Supplier Order → Confirmation. Never depends on a concrete supplier — every
    /// supplier-specific call goes through <see cref="ISupplierAdapter"/>.
    /// </summary>
    public class ProcurementEngine
    {
        private readonly IErpConnector _erp;
        private readonly List<ISupplierAdapter> _adapters;
        private readonly IAuditLogger _auditLogger;
        private readonly PurchaseRequestRepository _purchaseRequestRepository;
        private readonly SupplierProductMappingRepository _mappingRepository;
        private readonly SupplierOfferRepository _offerRepository;
        private readonly SupplierSelectionRepository _selectionRepository;
        private readonly ApprovalRequestRepository _approvalRepository;
        private readonly PurchaseOrderRepository _purchaseOrderRepository;
        private readonly PolicyRepository _policyRepository;

        /// <summary>Lines sourced as part of an article group during the current SourcePurchaseRequestAsync call.</summary>
        private readonly Dictionary<int, LineOutcome> _groupedThisRun = new Dictionary<int, LineOutcome>();

        /// <summary>
        /// Which other open lines of the same article may join a line's group (19 nov 2026, user:
        /// "Als ik 5 regels van artikel A selecteer om te sourcen en er staan 10 regels voor artikel A
        /// ... wordt er voor alle 10 de regels gesourced. Dat lijkt me niet logisch"). Null = any open
        /// line (the 18 nov behaviour, still used when no run is active).
        /// </summary>
        private Func<PurchaseRequestLine, bool> _groupScope;

        /// <summary>
        /// Optional step log for sourcing (19 nov 2026): the host writes it to its log file, so a slow or
        /// stuck sourcing run shows which line and which supplier it is on.
        /// </summary>
        public Action<string> Trace { get; set; }

        private void Log(string text) { try { Trace?.Invoke(text); } catch { /* logging never breaks sourcing */ } }

        /// <summary>True between BeginSourcingRun and EndSourcingRun: grouped outcomes are kept across requests.</summary>
        private bool _runActive;

        /// <summary>
        /// Starts sourcing a selection of requests: lines of the same article are only combined with
        /// lines of these same requests, and each article group is sourced once for the whole
        /// selection instead of once per selected request. End with <see cref="EndSourcingRun"/>.
        /// </summary>
        public void BeginSourcingRun(IReadOnlyCollection<int> purchaseRequestIds)
        {
            var scope = new HashSet<int>(purchaseRequestIds ?? Array.Empty<int>());
            _groupScope = l => scope.Contains(l.PurchaseRequestId);
            _groupedThisRun.Clear();
            _runActive = true;
        }

        public void EndSourcingRun()
        {
            _groupScope = null;
            _groupedThisRun.Clear();
            _runActive = false;
        }

        public ProcurementEngine(
            IErpConnector erp,
            IEnumerable<ISupplierAdapter> adapters,
            IAuditLogger auditLogger,
            PurchaseRequestRepository purchaseRequestRepository,
            SupplierProductMappingRepository mappingRepository,
            SupplierOfferRepository offerRepository,
            SupplierSelectionRepository selectionRepository,
            ApprovalRequestRepository approvalRepository,
            PurchaseOrderRepository purchaseOrderRepository,
            PolicyRepository policyRepository)
        {
            _erp = erp ?? throw new ArgumentNullException(nameof(erp));
            _adapters = adapters?.ToList() ?? new List<ISupplierAdapter>();
            _auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
            _purchaseRequestRepository = purchaseRequestRepository ?? throw new ArgumentNullException(nameof(purchaseRequestRepository));
            _mappingRepository = mappingRepository ?? throw new ArgumentNullException(nameof(mappingRepository));
            _offerRepository = offerRepository ?? throw new ArgumentNullException(nameof(offerRepository));
            _selectionRepository = selectionRepository ?? throw new ArgumentNullException(nameof(selectionRepository));
            _approvalRepository = approvalRepository ?? throw new ArgumentNullException(nameof(approvalRepository));
            _purchaseOrderRepository = purchaseOrderRepository ?? throw new ArgumentNullException(nameof(purchaseOrderRepository));
            _policyRepository = policyRepository ?? throw new ArgumentNullException(nameof(policyRepository));
        }

        public Task<IReadOnlyList<PurchaseRequest>> GetOpenPurchaseRequestsAsync() => _erp.GetOpenPurchaseRequestsAsync();

        public Task<IReadOnlyList<SupplierOffer>> GetOffersForLineAsync(int purchaseRequestLineId) =>
            _offerRepository.GetByLineIdAsync(purchaseRequestLineId);

        public Task<IReadOnlyList<ApprovalRequest>> GetPendingApprovalsAsync() => _approvalRepository.GetPendingAsync();

        public Task<SupplierSelection> GetSelectionForLineAsync(int purchaseRequestLineId) =>
            _selectionRepository.GetByLineIdAsync(purchaseRequestLineId);

        /// <summary>Latest selection per line, in one round-trip per 1000 lines (for the requests grid).</summary>
        public Task<IReadOnlyDictionary<int, SupplierSelection>> GetSelectionsForLinesAsync(IReadOnlyCollection<int> purchaseRequestLineIds) =>
            _selectionRepository.GetLatestByLineIdsAsync(purchaseRequestLineIds);

        /// <summary>Spec §6 steps 1-11 for every line of one purchase request. Stops a line at the approval gate (step 8) when the policy requires a human.</summary>
        public async Task SourcePurchaseRequestAsync(int purchaseRequestId)
        {
            var request = await _purchaseRequestRepository.GetByIdAsync(purchaseRequestId);
            if (request == null)
                throw new InvalidOperationException($"Purchase request {purchaseRequestId} not found.");

            Log($"Aanvraag {request.Id} ({request.ErpRequestNumber}): sourcing gestart");
            ValidateRequest(request);

            await _purchaseRequestRepository.UpdateStatusAsync(request.Id, PurchaseRequestStatus.Sourcing);
            await _auditLogger.LogAsync("PurchaseRequest", request.Id.ToString(), "SOURCING_STARTED", "Success");

            var activeAdapters = await GetActiveAdaptersAsync();
            var approvalPolicy = await _policyRepository.GetApprovalPolicyAsync()
                ?? new ApprovalPolicy { MaxOrderValueForAutoApproval = 0, MaxPriceVariancePercentage = 0 };

            var anyPendingApproval = false;
            var anyException = false;
            if (!_runActive) _groupedThisRun.Clear();

            foreach (var line in request.Lines)
            {
                // Already handled as part of another line's article group in this run (18 nov 2026).
                var outcome = _groupedThisRun.TryGetValue(line.Id, out var groupedOutcome)
                    ? groupedOutcome
                    : await SourceAndProcessLineAsync(line, activeAdapters, approvalPolicy);
                if (outcome == LineOutcome.PendingApproval) anyPendingApproval = true;
                if (outcome == LineOutcome.Exception) anyException = true;
            }

            // Sourcing only gets a line as far as a SupplierSelection (spec correction, aug 2026:
            // ordering is a separate, explicit step — see PlaceOrdersAsync) — so the "everything
            // went fine" outcome here is ReadyToOrder, not Ordered.
            var finalStatus =
                anyPendingApproval ? PurchaseRequestStatus.WaitingApproval :
                anyException ? PurchaseRequestStatus.Exception :
                PurchaseRequestStatus.ReadyToOrder;

            await _purchaseRequestRepository.UpdateStatusAsync(request.Id, finalStatus);
            await _auditLogger.LogAsync("PurchaseRequest", request.Id.ToString(), "SOURCING_COMPLETED", finalStatus.ToString());
            Log($"Aanvraag {request.Id} ({request.ErpRequestNumber}): klaar, {finalStatus}");
        }

        /// <summary>
        /// Spec §8.2: user picks a different offer than the engine's proposal. A reason used to be
        /// required here (part of the audit trail) — dropped (user request, 20 okt 2026) once offers
        /// became directly selectable via a checkbox in MainForm's grid instead of only through the
        /// old OfferComparisonForm dialog's reason box, for a lower-friction pick. ReasonSummary still
        /// records who made the choice, just without a mandatory free-text justification attached.
        /// </summary>
        /// <summary>
        /// Sources a line (and its article group) again for a total quantity the user chose (offers
        /// grid, 18 nov 2026), e.g. 25,000 instead of the 23,495 needed. Clears an existing choice of
        /// the line's bundle first. Prices come fresh from the suppliers at the new quantity.
        /// </summary>
        public async Task ResourceLineWithQuantityAsync(int purchaseRequestLineId, int totalQuantity, string user)
        {
            if (totalQuantity <= 0)
                throw new InvalidOperationException("Het aantal moet groter dan 0 zijn.");

            var line = await GetLineAsync(purchaseRequestLineId);
            if (await _purchaseOrderRepository.HasOrderForLineAsync(line.Id))
                throw new InvalidOperationException("Deze regel is al besteld; het aantal kan niet meer aangepast worden.");

            if (await _selectionRepository.GetByLineIdAsync(line.Id) != null)
                await DeselectOfferAsync(line.Id, user);

            var activeAdapters = await GetActiveAdaptersAsync();
            var approvalPolicy = await _policyRepository.GetApprovalPolicyAsync()
                ?? new ApprovalPolicy { MaxOrderValueForAutoApproval = 0, MaxPriceVariancePercentage = 0 };

            // Re-sourced with the same lines it was bundled with, not with every open line of the
            // article (19 nov 2026): a line outside the bundle stays as it is.
            var bundleLineIds = new HashSet<int> { line.Id };
            var bundleKey = (await _offerRepository.GetByLineIdAsync(line.Id)).Select(o => o.BundleKey).FirstOrDefault(k => !string.IsNullOrEmpty(k));
            if (bundleKey != null)
                foreach (var sibling in await _offerRepository.GetByBundleKeyAsync(bundleKey))
                    bundleLineIds.Add(sibling.PurchaseRequestLineId);

            _groupedThisRun.Clear();
            var previousScope = _groupScope;
            _groupScope = l => bundleLineIds.Contains(l.Id);
            LineOutcome outcome;
            try
            {
                outcome = await SourceAndProcessLineAsync(line, activeAdapters, approvalPolicy, totalQuantity);
            }
            finally
            {
                _groupScope = previousScope;
            }

            if (outcome == LineOutcome.PendingApproval)
                await _purchaseRequestRepository.UpdateStatusAsync(line.PurchaseRequestId, PurchaseRequestStatus.WaitingApproval);
            else if (outcome == LineOutcome.Exception)
                await _purchaseRequestRepository.UpdateStatusAsync(line.PurchaseRequestId, PurchaseRequestStatus.Exception);
            else
                await RecomputeRequestStatusIfFullySelectedAsync(line.PurchaseRequestId);
        }

        public async Task SelectOfferManuallyAsync(int purchaseRequestLineId, int selectedOfferId, string reason, string user)
        {
            var offer = await _offerRepository.GetByIdAsync(selectedOfferId);
            if (offer == null || offer.PurchaseRequestLineId != purchaseRequestLineId)
                throw new InvalidOperationException("Offer does not belong to the given purchase request line.");

            var reasonSummary = string.IsNullOrWhiteSpace(reason)
                ? $"Handmatig gekozen door {user}"
                : $"Handmatig gekozen door {user}: {reason}";

            await SelectOnLineAsync(purchaseRequestLineId, offer, reasonSummary, user, replaceExisting: false);

            // Sourcing per article (18 nov 2026): the same choice on every other line of the bundle
            // that isn't ordered yet and hasn't chosen outside the bundle.
            foreach (var sibling in await GetBundleSiblingsAsync(offer))
            {
                var existing = await _selectionRepository.GetByLineIdAsync(sibling.PurchaseRequestLineId);
                if (existing != null && existing.SelectedOffer?.BundleKey != offer.BundleKey) continue;
                await SelectOnLineAsync(sibling.PurchaseRequestLineId, sibling, reasonSummary + " (via bundel)", user, replaceExisting: true);
            }
        }

        private async Task SelectOnLineAsync(int purchaseRequestLineId, SupplierOffer offer, string reasonSummary, string user, bool replaceExisting)
        {
            var line = await GetLineAsync(purchaseRequestLineId);
            if (replaceExisting)
                await _selectionRepository.DeleteByLineIdAsync(purchaseRequestLineId);

            // A manual choice replaces a pending proposal.
            await _approvalRepository.DeletePendingForLineAsync(purchaseRequestLineId);

            var selection = new SupplierSelection
            {
                PurchaseRequestLineId = purchaseRequestLineId,
                SelectedOfferId = offer.Id,
                ReasonSummary = reasonSummary,
                Mode = SelectionMode.Manual
            };
            await _selectionRepository.AddAsync(selection);
            await _auditLogger.LogAsync("PurchaseRequestLine", purchaseRequestLineId.ToString(), "SUPPLIER_SELECTED_MANUAL", "Success",
                offer.SupplierCode, responsePayload: selection.ReasonSummary, userOrSystem: user);

            await RecomputeRequestStatusIfFullySelectedAsync(line.PurchaseRequestId);
        }

        /// <summary>The same offer (VariantKey) on the other lines of its bundle, for lines not on a PO yet. Empty when not bundled.</summary>
        private async Task<List<SupplierOffer>> GetBundleSiblingsAsync(SupplierOffer offer)
        {
            var result = new List<SupplierOffer>();
            if (string.IsNullOrEmpty(offer?.BundleKey)) return result;

            foreach (var sibling in await _offerRepository.GetByBundleKeyAsync(offer.BundleKey))
            {
                if (sibling.PurchaseRequestLineId == offer.PurchaseRequestLineId || sibling.VariantKey != offer.VariantKey) continue;
                if (await _purchaseOrderRepository.HasOrderForLineAsync(sibling.PurchaseRequestLineId)) continue;
                result.Add(sibling);
            }
            return result;
        }

        /// <summary>
        /// Reverts a line back to "no offer selected" — the inverse of SelectOfferManuallyAsync (user
        /// request, 20 okt 2026: unticking "Select" in MainForm's offers grid should actually clear
        /// the choice, not just revert itself back to checked on the next refresh). SupplierSelection
        /// rows are deleted outright rather than kept as inactive history — there's no "no offer"
        /// representation for SelectedOfferId (a required int), and the audit log (a separate,
        /// append-only table) already records SUPPLIER_SELECTED_MANUAL/_AUTO regardless, so nothing
        /// about who chose what when is actually lost. Workflow status moves back to Sourcing, since
        /// RecomputeRequestStatusIfFullySelectedAsync only reaches ReadyToOrder once every line has a
        /// selection again. Refused once the request is already Ordered — a real ERP PO exists for it
        /// by then, so clearing the selection here wouldn't undo that anyway.
        /// </summary>
        public async Task DeselectOfferAsync(int purchaseRequestLineId, string user)
        {
            var line = await GetLineAsync(purchaseRequestLineId);
            var request = await _purchaseRequestRepository.GetByIdAsync(line.PurchaseRequestId);
            if (request != null && request.Status == PurchaseRequestStatus.Ordered)
                throw new InvalidOperationException("Deze aanvraag is al besteld — de offertekeuze kan niet meer ongedaan gemaakt worden.");

            var current = await _selectionRepository.GetByLineIdAsync(purchaseRequestLineId);
            await ClearSelectionAsync(line, user);

            // Bundle (18 nov 2026): unticking one line clears the bundle's choice on its other lines too.
            if (current?.SelectedOffer != null)
            {
                foreach (var sibling in await GetBundleSiblingsAsync(current.SelectedOffer))
                {
                    var siblingSelection = await _selectionRepository.GetByLineIdAsync(sibling.PurchaseRequestLineId);
                    if (siblingSelection?.SelectedOffer?.BundleKey != current.SelectedOffer.BundleKey) continue;
                    await ClearSelectionAsync(await GetLineAsync(sibling.PurchaseRequestLineId), user);
                }
            }
        }

        private async Task ClearSelectionAsync(PurchaseRequestLine line, string user)
        {
            await _selectionRepository.DeleteByLineIdAsync(line.Id);
            await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "SUPPLIER_SELECTION_CLEARED", "Success", userOrSystem: user);

            await _purchaseRequestRepository.UpdateStatusAsync(line.PurchaseRequestId, PurchaseRequestStatus.Sourcing);
            await _auditLogger.LogAsync("PurchaseRequest", line.PurchaseRequestId.ToString(), "SELECTION_CLEARED_BACK_TO_SOURCING", "Success", userOrSystem: user);
        }

        /// <summary>Spec §8.3: decide a line that failed the auto-approve criteria.</summary>
        public async Task ApproveAsync(int approvalRequestId, bool approve, string comment, string user)
        {
            var allPending = await _approvalRepository.GetPendingAsync();
            var pending = allPending.FirstOrDefault(a => a.Id == approvalRequestId);
            if (pending == null)
                throw new InvalidOperationException($"Approval request {approvalRequestId} not found or already decided.");

            // Sourcing per article (18 nov 2026): deciding one line of a bundle decides the bundle.
            var toDecide = new List<ApprovalRequest> { pending };
            var bundleKey = pending.ProposedOffer?.BundleKey;
            if (!string.IsNullOrEmpty(bundleKey))
                toDecide.AddRange(allPending.Where(a => a.Id != pending.Id && a.ProposedOffer?.BundleKey == bundleKey));

            foreach (var request in toDecide)
            {
                var requestComment = request.Id == pending.Id ? comment : $"{comment} (via bundel, verzoek {pending.Id})";
                await _approvalRepository.DecideAsync(
                    request.Id,
                    approve ? ApprovalDecision.Approved : ApprovalDecision.Rejected,
                    requestComment,
                    user);

                await _auditLogger.LogAsync("ApprovalRequest", request.Id.ToString(),
                    approve ? "APPROVAL_GRANTED" : "APPROVAL_REJECTED", "Success",
                    responsePayload: requestComment, userOrSystem: user);

                if (!approve) continue;

                var offer = await _offerRepository.GetByIdAsync(request.ProposedOfferId);
                var line = await GetLineAsync(request.PurchaseRequestLineId);

                var selection = new SupplierSelection
                {
                    PurchaseRequestLineId = request.PurchaseRequestLineId,
                    SelectedOfferId = offer.Id,
                    ReasonSummary = $"Handmatig goedgekeurd door {user}. Reden(en) voor goedkeuring: {request.Reasons}. Commentaar: {requestComment}",
                    Mode = SelectionMode.Manual
                };
                await _selectionRepository.AddAsync(selection);

                await RecomputeRequestStatusIfFullySelectedAsync(line.PurchaseRequestId);
            }
        }

        private static void ValidateRequest(PurchaseRequest request)
        {
            if (request.Lines == null || request.Lines.Count == 0)
                throw new InvalidOperationException($"Purchase request {request.Id} has no lines.");

            foreach (var line in request.Lines)
            {
                // No longer required (19 nov 2026, user: "Als er wel een DigiKey link bekend is hoeven
                // wat mij betreft de regels zonder Manufacturing Part niet geskipped te worden"). A line
                // without one is sourced through the known supplier mappings (Part_Vendor, Supplier
                // Mapping); only the product search, which needs an MPN, is skipped for it.
                if (line.RequestedQuantity <= 0)
                    throw new InvalidOperationException($"Line {line.Id}: RequestedQuantity must be positive.");
            }
        }

        private async Task<List<ISupplierAdapter>> GetActiveAdaptersAsync()
        {
            var preferences = await _policyRepository.GetSupplierPreferencesAsync();
            var activeCodes = new HashSet<string>(
                preferences.Where(p => p.Active).Select(p => p.SupplierCode),
                StringComparer.OrdinalIgnoreCase);

            // No preferences configured yet (fresh database) — fall back to every registered adapter.
            return activeCodes.Count == 0
                ? _adapters.ToList()
                : _adapters.Where(a => activeCodes.Contains(a.SupplierCode)).ToList();
        }

        private async Task<PurchaseRequestLine> GetLineAsync(int purchaseRequestLineId)
        {
            // PurchaseRequestLine has no dedicated repository (it's always accessed through its
            // parent PurchaseRequest); a small linear scan over open requests is fine at prototype scale.
            var openRequests = await _purchaseRequestRepository.GetAllAsync();
            foreach (var request in openRequests)
            {
                var line = request.Lines.FirstOrDefault(l => l.Id == purchaseRequestLineId);
                if (line != null) return line;
            }
            throw new InvalidOperationException($"Purchase request line {purchaseRequestLineId} not found.");
        }

        private async Task<LineOutcome> SourceAndProcessLineAsync(
            PurchaseRequestLine line, IReadOnlyList<ISupplierAdapter> activeAdapters, ApprovalPolicy approvalPolicy,
            int? totalQuantityOverride = null)
        {
            // A line that already has a SupplierSelection was already sourced, selected and (at
            // least attempted to be) ordered — either automatically or via manual approval/
            // override. Re-running the pipeline for it would place a second order for the same
            // line, so treat it as already handled instead.
            var existingSelection = await _selectionRepository.GetByLineIdAsync(line.Id);
            if (existingSelection != null)
            {
                await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "SOURCING_SKIPPED_ALREADY_SELECTED", "Success",
                    responsePayload: $"SupplierSelectionId={existingSelection.Id}");
                return LineOutcome.Selected;
            }

            // Sourcing per article (user decision, 18 nov 2026): the open lines of the same article
            // are sourced together, since 19 nov only those within the selection (_groupScope) — offers and the packaging choice on the summed need, so a full reel
            // is compared against the total demand instead of against one line. A line without an
            // article id (manual test request) is a group of one.
            var group = new List<PurchaseRequestLine>();
            if (!string.IsNullOrWhiteSpace(line.ErpArticleId))
                group.AddRange((await _purchaseRequestRepository.GetOpenLinesForArticleAsync(line.ErpArticleId))
                    .Where(l => _groupScope == null || _groupScope(l)));
            if (group.All(l => l.Id != line.Id))
                group.Add(line);
            group = group.OrderBy(l => l.RequiredDate ?? DateTime.MaxValue).ThenBy(l => l.Id).ToList();
            Log($"Regel {line.Id} ({line.ErpArticleId}): groep van {group.Count} regel(s)");
            // Marks where this sourcing starts for every line in the group, and which line's audit events
            // explain it (19 nov 2026: the reason for an Exception is shown with the selected request).
            foreach (var member in group)
                await _auditLogger.LogAsync("PurchaseRequestLine", member.Id.ToString(), "SOURCING_LINE_STARTED", "Success",
                    requestPayload: $"ViaRegel={line.Id}; GroupLines={group.Count}");

            // Sourcing again replaces the previous offers instead of adding to them (18 nov 2026).
            foreach (var member in group)
            {
                var removedOffers = await _offerRepository.DeleteForResourcingAsync(member.Id);
                if (removedOffers > 0)
                    await _auditLogger.LogAsync("PurchaseRequestLine", member.Id.ToString(), "OLD_OFFERS_REMOVED", "Success",
                        responsePayload: $"Removed={removedOffers}");
            }

            // Packaging policy + attrition per component type/category (user request, 17 nov 2026).
            // Attrition stays per line (each line is its own production run), summed for the group.
            var maxUnitCost = ApprovalEvaluator.GetReferenceUnitPrice(await _erp.GetPartCostAsync(line.ErpArticleId));
            var classification = await GetComponentClassificationAsync(line);
            var packagingPolicy = PackagingRules.ResolvePolicy(await _policyRepository.GetPackagingPoliciesAsync(), classification);
            var attritionRule = AttritionCalculator.FindRule(await _policyRepository.GetAttritionRulesAsync(), classification, maxUnitCost);
            var attritionPerLine = group.ToDictionary(l => l.Id, l => AttritionCalculator.CalculateExtra(l.RequestedQuantity, attritionRule));
            var totalRequested = group.Sum(l => l.RequestedQuantity);
            var totalAttrition = attritionPerLine.Values.Sum();
            var attritionByRule = totalAttrition;

            // A quantity the user typed on an offer (18 nov 2026: "Wat nu als ik besluit om er 25000
            // stuks te willen bestellen"): the total to source for. Above the need, the extra counts as
            // planned, not as surplus. Below it (30 nov 2026, Leen: "als mijn request een vpe is dan is er
            // vaak al rekening gehouden met uitval. Dan wil ik ook niet nog eens een extra vpe moeten
            // bestellen"), the extra for attrition shrinks or goes away; never below the requested total.
            int neededTotal;
            if (totalQuantityOverride.HasValue && totalQuantityOverride.Value < totalRequested + totalAttrition)
            {
                neededTotal = Math.Max(totalRequested, totalQuantityOverride.Value);
                var remaining = neededTotal - totalRequested;
                foreach (var member in group)
                {
                    var keep = Math.Min(attritionPerLine[member.Id], remaining);
                    attritionPerLine[member.Id] = keep;
                    remaining -= keep;
                }
                totalAttrition = attritionPerLine.Values.Sum();
            }
            else
            {
                neededTotal = Math.Max(totalRequested + totalAttrition, totalQuantityOverride ?? 0);
            }
            if (totalQuantityOverride.HasValue)
                await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "QUANTITY_OVERRIDE", "Success",
                    responsePayload: $"Requested={totalQuantityOverride}; Need={totalRequested + attritionByRule}; Used={neededTotal}; Attrition={totalAttrition}");
            await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "PACKAGING_POLICY_RESOLVED", "Success",
                responsePayload: $"Type={classification?.ComponentType ?? "-"}; Category={classification?.Category ?? "-"}; " +
                                 $"Policy={packagingPolicy?.ComponentCategory ?? "-"}; MaxUnitCost={maxUnitCost?.ToString() ?? "-"}; " +
                                 $"AttritionRule={(attritionRule == null ? "-" : attritionRule.AppliesTo)}; Extra={totalAttrition}; " +
                                 $"GroupLines={group.Count}; GroupRequested={totalRequested}");

            var mappings = await ResolveProductMappingsAsync(line, activeAdapters);
            if (mappings.Count == 0)
            {
                await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "SOURCING_NO_MATCH", "Exception");
                return LineOutcome.Exception;
            }

            var templates = new List<SupplierOffer>();
            foreach (var kvp in mappings)
            {
                var adapter = kvp.Key;
                if (adapter.Capabilities.Pricing != CapabilityStatus.Supported ||
                    adapter.Capabilities.Availability != CapabilityStatus.Supported)
                {
                    // Spec §5: a missing capability is skipped, never a hard failure.
                    continue;
                }

                var clock = System.Diagnostics.Stopwatch.StartNew();
                Log($"Regel {line.Id}: offers ophalen bij {adapter.SupplierCode} ({kvp.Value.SupplierPartNumber})");
                try
                {
                    templates.AddRange(await BuildOffersAsync(adapter, line, kvp.Value.SupplierPartNumber, kvp.Value.Confidence,
                        packagingPolicy, totalRequested, neededTotal - totalRequested, maxUnitCost));
                    Log($"Regel {line.Id}: {adapter.SupplierCode} klaar ({clock.ElapsedMilliseconds} ms)");
                }
                catch (SupplierException ex)
                {
                    Log($"Regel {line.Id}: {adapter.SupplierCode} mislukt na {clock.ElapsedMilliseconds} ms: {ex.Message}");
                    await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "OFFER_BUILD_FAILED", "Error",
                        adapter.SupplierCode, requestPayload: $"SupplierPartNumber={kvp.Value.SupplierPartNumber}", error: ex.Message);
                }
            }

            if (templates.Count == 0)
            {
                await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "SOURCING_NO_OFFERS", "Exception");
                return LineOutcome.Exception;
            }

            // A quantity raised by the user shows up as surplus too (user, 18 nov 2026: "om de velden
            // logisch te houden": Quantity = need + attrition + surplus), but was already left out of
            // ComparisonCost above: it's a deliberate choice, not a packaging disadvantage.
            var plannedExtra = neededTotal - (totalRequested + totalAttrition);
            if (plannedExtra > 0)
                foreach (var template in templates)
                    template.SurplusQuantity += plannedExtra;

            // The choice is made once, on the group totals; the earliest line is the reference for
            // the required date (the strictest one).
            var referenceLine = group[0];
            var selectionResult = SupplierSelectionEngine.SelectBestOffer(templates, referenceLine, packagingPolicy, maxUnitCost);

            // Every line gets its own copy of the group's offers (same quantities and prices, its own
            // requested quantity and attrition), linked by BundleKey: choosing, approving and ordering
            // one line of the bundle does the same for the others.
            var bundleKey = group.Count > 1 || totalQuantityOverride.HasValue ? Guid.NewGuid().ToString("N") : null;
            var copiesPerLine = new Dictionary<int, List<SupplierOffer>>();
            foreach (var member in group)
            {
                // An offer without attrition (whole packages, 30 nov 2026) has none on any line either.
                var copies = templates.Select(t => CopyForLine(t, member, t.AttritionQuantity == 0 ? 0 : attritionPerLine[member.Id],
                    bundleKey, group.Count, neededTotal)).ToList();
                copiesPerLine[member.Id] = copies;
            }
            await _offerRepository.AddRangeAsync(copiesPerLine.Values.SelectMany(c => c).ToList());
            foreach (var member in group)
                await _auditLogger.LogAsync("PurchaseRequestLine", member.Id.ToString(), "OFFERS_BUILT", "Success",
                    requestPayload: $"OfferCount={templates.Count}; GroupLines={group.Count}" + (bundleKey != null ? $"; BundleKey={bundleKey}" : ""));

            if (selectionResult.SelectedOffer == null)
            {
                foreach (var member in group)
                {
                    await _auditLogger.LogAsync("PurchaseRequestLine", member.Id.ToString(), "SELECTION_FAILED", "Exception",
                        error: selectionResult.ReasonSummary);
                    if (member.Id != line.Id)
                        await _purchaseRequestRepository.UpdateStatusAsync(member.PurchaseRequestId, PurchaseRequestStatus.Exception);
                }
                foreach (var member in group) _groupedThisRun[member.Id] = LineOutcome.Exception;
                return LineOutcome.Exception;
            }

            var selectedIndex = templates.IndexOf(selectionResult.SelectedOffer);
            var selected = selectionResult.SelectedOffer;
            var reasonSummary = group.Count > 1
                ? $"{selectionResult.ReasonSummary} (samen gesourced met {group.Count - 1} andere regel(s) van dit artikel, totaal {neededTotal} nodig)"
                : selectionResult.ReasonSummary;

            var preference = await _policyRepository.GetSupplierPreferenceAsync(selected.SupplierCode);
            var evaluation = ApprovalEvaluator.Evaluate(selected, referenceLine, approvalPolicy, preference, maxUnitCost);

            if (evaluation.IsAutoApproved)
            {
                foreach (var member in group)
                {
                    var memberOffer = copiesPerLine[member.Id][selectedIndex];
                    await _selectionRepository.AddAsync(new SupplierSelection
                    {
                        PurchaseRequestLineId = member.Id,
                        SelectedOfferId = memberOffer.Id,
                        ReasonSummary = reasonSummary,
                        Mode = SelectionMode.Automatic
                    });
                    await _auditLogger.LogAsync("PurchaseRequestLine", member.Id.ToString(), "SUPPLIER_SELECTED", "Success",
                        selected.SupplierCode, responsePayload: reasonSummary);
                    if (member.Id != line.Id)
                        await RecomputeRequestStatusIfFullySelectedAsync(member.PurchaseRequestId);
                    _groupedThisRun[member.Id] = LineOutcome.Selected;
                }

                return LineOutcome.Selected;
            }

            var reasons = string.Join("; ", evaluation.Reasons);
            foreach (var member in group)
            {
                var approval = new ApprovalRequest
                {
                    PurchaseRequestLineId = member.Id,
                    ProposedOfferId = copiesPerLine[member.Id][selectedIndex].Id,
                    Reasons = reasons
                };
                await _approvalRepository.AddAsync(approval);
                await _auditLogger.LogAsync("PurchaseRequestLine", member.Id.ToString(), "APPROVAL_REQUIRED", "Pending",
                    selected.SupplierCode, responsePayload: reasons);
                if (member.Id != line.Id)
                    await _purchaseRequestRepository.UpdateStatusAsync(member.PurchaseRequestId, PurchaseRequestStatus.WaitingApproval);
                _groupedThisRun[member.Id] = LineOutcome.PendingApproval;
            }
            return LineOutcome.PendingApproval;
        }

        /// <summary>One line's copy of a group offer: the group's quantities/prices, this line's own requested quantity and attrition.</summary>
        private static SupplierOffer CopyForLine(SupplierOffer template, PurchaseRequestLine line, int attritionQuantity,
            string bundleKey, int bundleLineCount, int bundleNeededQuantity)
        {
            return new SupplierOffer
            {
                PurchaseRequestLineId = line.Id,
                SupplierCode = template.SupplierCode,
                SupplierPartNumber = template.SupplierPartNumber,
                Manufacturer = template.Manufacturer,
                ManufacturerPartNumber = template.ManufacturerPartNumber,
                RequestedQuantity = line.RequestedQuantity,
                OfferedQuantity = template.OfferedQuantity,
                AttritionQuantity = attritionQuantity,
                SurplusQuantity = template.SurplusQuantity,
                UnitPrice = template.UnitPrice,
                MainUnitPrice = template.MainUnitPrice,
                Currency = template.Currency,
                TotalPrice = template.TotalPrice,
                MinimumOrderQuantity = template.MinimumOrderQuantity,
                OrderMultiple = template.OrderMultiple,
                PackagingType = template.PackagingType,
                PackagingQuantity = template.PackagingQuantity,
                ReelType = template.ReelType,
                ReelingFee = template.ReelingFee,
                RemainderSupplierPartNumber = template.RemainderSupplierPartNumber,
                RemainderQuantity = template.RemainderQuantity,
                RemainderUnitPrice = template.RemainderUnitPrice,
                RemainderPackagingType = template.RemainderPackagingType,
                AvailableQuantity = template.AvailableQuantity,
                LeadTimeDays = template.LeadTimeDays,
                EstimatedDeliveryDate = template.EstimatedDeliveryDate,
                ShippingCost = template.ShippingCost,
                Tax = template.Tax,
                LandedCost = template.LandedCost,
                ComparisonCost = template.ComparisonCost,
                MatchConfidence = template.MatchConfidence,
                ExpiresAt = template.ExpiresAt,
                BundleKey = bundleKey,
                BundleLineCount = bundleKey != null ? bundleLineCount : 0,
                BundleNeededQuantity = bundleKey != null ? bundleNeededQuantity : 0
            };
        }

        private async Task<Dictionary<ISupplierAdapter, (string SupplierPartNumber, MatchConfidence Confidence)>> ResolveProductMappingsAsync(
            PurchaseRequestLine line, IReadOnlyList<ISupplierAdapter> activeAdapters)
        {
            var searchTasks = activeAdapters.Select(adapter => ResolveOneMappingAsync(line, adapter));
            var resolved = await Task.WhenAll(searchTasks);

            var results = new Dictionary<ISupplierAdapter, (string, MatchConfidence)>();
            foreach (var (adapter, supplierPartNumber, confidence) in resolved)
            {
                if (supplierPartNumber != null)
                    results[adapter] = (supplierPartNumber, confidence);
            }
            return results;
        }

        private async Task<(ISupplierAdapter Adapter, string SupplierPartNumber, MatchConfidence Confidence)> ResolveOneMappingAsync(
            PurchaseRequestLine line, ISupplierAdapter adapter)
        {
            var existing = await _mappingRepository.FindAsync(line.ErpArticleId, adapter.SupplierCode);

            // A cached mapping with a blank SupplierPartNumber is unusable (BuildOfferAsync's
            // GetPricingAsync/GetAvailabilityAsync throw "SupplierPartNumber is required" on it,
            // logged as OFFER_BUILD_FAILED) — found in practice (okt 2026): once such a row exists,
            // every future sourcing attempt for that article/supplier silently reused it and never
            // searched again, since the branch below never even runs. Treated the same as "no mapping
            // yet" so a fresh search gets a chance to self-heal it (see the update-in-place branch
            // below) instead of a one-time bad search result blocking that article/supplier forever.
            // Rejected in Supplier Mapping (30 nov 2026, Leen: a wrong DigiKey match, "kun je die
            // specifiek voor die afgewezen code overslaan? Mogelijk zijn andere matches wel correct"):
            // search again, but never pick a code rejected for this mapping.
            var rejectedCodes = existing != null
                ? await _mappingRepository.GetRejectedCodesAsync(existing.Id)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existing != null && existing.MatchConfidence == MatchConfidence.Rejected && !string.IsNullOrWhiteSpace(existing.SupplierPartNumber))
                rejectedCodes.Add(existing.SupplierPartNumber.Trim());
            bool IsUsable(SupplierProduct p) => !string.IsNullOrWhiteSpace(p.SupplierPartNumber) && !rejectedCodes.Contains(p.SupplierPartNumber.Trim());

            var hasUsableMapping = existing != null && existing.MatchConfidence != MatchConfidence.Rejected
                && !rejectedCodes.Contains((existing.SupplierPartNumber ?? string.Empty).Trim()) && !string.IsNullOrWhiteSpace(existing.SupplierPartNumber);
            if (hasUsableMapping)
                return (adapter, existing.SupplierPartNumber, existing.MatchConfidence);

            if (adapter.Capabilities.ProductSearch != CapabilityStatus.Supported)
                return (adapter, null, MatchConfidence.Unknown);

            // Searching needs a manufacturer part number (MAX Part_Master.VIEWER_01); without one only a
            // known mapping can be used (19 nov 2026).
            if (string.IsNullOrWhiteSpace(line.ManufacturerPartNumber))
            {
                await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "PRODUCT_SEARCH_SKIPPED_NO_MPN", "Exception", adapter.SupplierCode,
                    responsePayload: $"ErpArticleId={line.ErpArticleId}; geen Manufacturing Part in MAX en geen bekende koppeling");
                return (adapter, null, MatchConfidence.Unknown);
            }

            try
            {
                // MAX's Manufacturing Part often holds the manufacturer too ("VISHAY CRCW040210K0FKED"),
                // which DigiKey doesn't find (24 nov 2026). The whole text first, then the part that
                // looks like a part number.
                IReadOnlyList<SupplierProduct> products = null, firstUsable = null;
                SupplierException notFound = null;
                foreach (var mpn in ManufacturerPartSearchTerms(line.ManufacturerPartNumber))
                {
                    try
                    {
                        products = await adapter.SearchProductsAsync(new ProductSearchRequest
                        {
                            Manufacturer = line.Manufacturer,
                            ManufacturerPartNumber = mpn,
                            Description = line.Description,
                            Quantity = line.RequestedQuantity
                        });
                    }
                    catch (SupplierException ex) when (ex.ErrorCode == SupplierErrorCode.ProductNotFound)
                    {
                        notFound = ex;
                        products = null;
                        continue;
                    }
                    var usable = products?.Where(IsUsable).ToList();
                    if (usable == null || usable.Count == 0) continue;
                    // Keep the first usable result, but go on to the next term unless it's an exact
                    // match: "VISHAY CRCW..." can find look-alikes, the bare part number the part itself.
                    if (firstUsable == null) firstUsable = products;
                    if (usable.Any(p => p.MatchConfidence >= MatchConfidence.Exact))
                    {
                        firstUsable = products;
                        if (mpn != line.ManufacturerPartNumber)
                            Log($"Regel {line.Id}: {adapter.SupplierCode} gevonden op '{mpn}' (Manufacturing Part '{line.ManufacturerPartNumber}')");
                        break;
                    }
                }
                products = firstUsable ?? products;
                if (products == null && notFound != null) throw notFound;

                // Also excludes a match whose own SupplierPartNumber is blank (e.g. a marketplace-only
                // listing with no direct part number) — same "unusable" reasoning as above, applied
                // here so a mapping like that never gets cached in the first place.
                var best = products?
                    .Where(IsUsable)
                    .OrderByDescending(p => p.MatchConfidence)
                    .FirstOrDefault();
                if (best == null && rejectedCodes.Count > 0)
                {
                    Log($"Regel {line.Id}: {adapter.SupplierCode} vond alleen afgewezen code(s): {string.Join(", ", rejectedCodes)}");
                    return (adapter, null, MatchConfidence.Unknown);
                }
                if (best == null)
                {
                    await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "PRODUCT_NOT_FOUND", "Exception", adapter.SupplierCode);
                    return (adapter, null, MatchConfidence.Unknown);
                }

                int mappingId;
                if (existing != null)
                {
                    // Update in place, never AddAsync here — (ErpArticleId, SupplierCode) has a
                    // unique index, so a second insert for the same pair would violate it.
                    await _mappingRepository.UpdateSupplierPartAsync(existing.Id, best.SupplierPartNumber, best.Manufacturer, best.ManufacturerPartNumber, best.MatchConfidence);
                    mappingId = existing.Id;
                }
                else
                {
                    var mapping = new SupplierProductMapping
                    {
                        ErpArticleId = line.ErpArticleId,
                        SupplierCode = adapter.SupplierCode,
                        SupplierPartNumber = best.SupplierPartNumber,
                        Manufacturer = best.Manufacturer,
                        ManufacturerPartNumber = best.ManufacturerPartNumber,
                        MatchConfidence = best.MatchConfidence
                    };
                    await _mappingRepository.AddAsync(mapping);
                    mappingId = mapping.Id;
                }

                await _auditLogger.LogAsync("SupplierProductMapping", mappingId.ToString(), "PRODUCT_SEARCHED", "Success", adapter.SupplierCode,
                    requestPayload: $"Manufacturer={line.Manufacturer}; MPN={line.ManufacturerPartNumber}",
                    responsePayload: $"SupplierPartNumber={best.SupplierPartNumber}; Confidence={best.MatchConfidence}");

                return (adapter, best.SupplierPartNumber, best.MatchConfidence);
            }
            catch (SupplierException ex)
            {
                await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "PRODUCT_SEARCH_FAILED", "Error",
                    adapter.SupplierCode, error: ex.Message);
                return (adapter, null, MatchConfidence.Unknown);
            }
        }

        /// <summary>
        /// What to search a supplier for (24 nov 2026): the Manufacturing Part as it is, and when it has
        /// more than one word, each word with a digit in it, longest first ("VISHAY CRCW040210K0FKED" →
        /// "CRCW040210K0FKED"). A manufacturer name has no digits, a part number nearly always does.
        /// </summary>
        public static IReadOnlyList<string> ManufacturerPartSearchTerms(string manufacturingPart)
        {
            var terms = new List<string>();
            if (string.IsNullOrWhiteSpace(manufacturingPart)) return terms;
            var whole = manufacturingPart.Trim();
            terms.Add(whole);
            var words = whole.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 1)
                terms.AddRange(words
                    .Where(w => w.Length >= 4 && w.Any(char.IsDigit))
                    .OrderByDescending(w => w.Length)
                    .Where(w => !terms.Contains(w)));
            return terms;
        }

        /// <summary>
        /// UniPro_OmnifyPartType lookup (MAX). A failure (e.g. the view doesn't exist in this company
        /// database) must not stop sourcing: it's logged and the article falls under "Default".
        /// </summary>
        private async Task<ComponentClassification> GetComponentClassificationAsync(PurchaseRequestLine line)
        {
            try
            {
                return await _erp.GetComponentClassificationAsync(line.ErpArticleId);
            }
            catch (Exception ex)
            {
                await _auditLogger.LogAsync("PurchaseRequestLine", line.Id.ToString(), "COMPONENT_CLASSIFICATION_FAILED", "Error",
                    requestPayload: $"PartId={line.ErpArticleId}", error: ex.Message);
                return null;
            }
        }

        /// <summary>
        /// One offer per packaging variant the supplier has for the part (17 nov 2026: every variant is
        /// its own offer and cost decides, see PackagingRules), or one offer when the adapter reports no
        /// variants. Variants the packaging policy doesn't allow are still built, so the selection can
        /// reject them with a reason that shows up in the offers grid.
        /// </summary>
        private async Task<List<SupplierOffer>> BuildOffersAsync(
            ISupplierAdapter adapter, PurchaseRequestLine line, string supplierPartNumber, MatchConfidence confidence,
            PackagingPolicy policy, int requestedQuantity, int attritionQuantity, decimal? maxUnitCost)
        {
            // requestedQuantity/attritionQuantity are the totals of the article group (18 nov 2026).
            var neededQuantity = requestedQuantity + attritionQuantity;
            var pricing = await adapter.GetPricingAsync(supplierPartNumber, neededQuantity);
            var availability = await adapter.GetAvailabilityAsync(supplierPartNumber);

            IReadOnlyList<SupplierPackagingOption> packagingOptions = new List<SupplierPackagingOption>();
            if (adapter.Capabilities.Packaging == CapabilityStatus.Supported)
                packagingOptions = await adapter.GetPackagingOptionsAsync(supplierPartNumber, neededQuantity);

            // A rejected code never comes back as a packaging variant of another code either (30 nov 2026,
            // Leen: after a few rejects at DigiKey the same article returned: A104034DKR-ND's variants are
            // the rejected A104034CT-ND and A104034TR-ND).
            var rejectedCodes = await _mappingRepository.GetRejectedCodesAsync(line.ErpArticleId, adapter.SupplierCode);
            if (rejectedCodes.Count > 0 && packagingOptions != null && packagingOptions.Count > 0)
            {
                var kept = packagingOptions.Where(o => o == null || !rejectedCodes.Contains((o.SupplierPartNumber ?? string.Empty).Trim())).ToList();
                if (kept.Count < packagingOptions.Count)
                    Log($"Regel {line.Id}: {adapter.SupplierCode} afgewezen variant(en) overgeslagen: " +
                        string.Join(", ", packagingOptions.Where(o => o != null && !kept.Contains(o)).Select(o => o.SupplierPartNumber)));
                if (kept.Count == 0) return new List<SupplierOffer>();
                packagingOptions = kept;
            }

            var variants = packagingOptions != null && packagingOptions.Count > 0
                ? packagingOptions.ToList()
                : new List<SupplierPackagingOption> { null };

            var offers = new List<SupplierOffer>();
            var originalReelRequired = line.ReelRequirement &&
                (policy?.OriginalReelRequired ?? line.PackagingRequirement == PackagingRequirement.OriginalReel);

            // A Digi-Reel/re-reel or cut tape is never longer than a full reel (user, 18 nov 2026:
            // "DigiKey heeft geen reels waar er 23495 oppassen, dus dit kan helemaal niet"). From a full
            // reel's worth upward, those variants only make sense as the rest of a combination offer.
            var fullReelSize = variants
                .Where(v => v != null && v.PackagingType == PackagingType.OriginalReel && v.PackagingQuantity > 0)
                .Select(v => v.PackagingQuantity)
                .DefaultIfEmpty(0)
                .Max();

            foreach (var variant in variants)
            {
                if (fullReelSize > 0 && neededQuantity >= fullReelSize && variant != null &&
                    (variant.PackagingType == PackagingType.ReReel || variant.PackagingType == PackagingType.CutTape))
                {
                    // Still used as the rest of a combination offer (CombinationOfferBuilder), just not on its own.
                    continue;
                }

                // A request of exactly whole packages of this variant (a VPE: full reel, tray, tube) already
                // has attrition in it (30 nov 2026, Leen: "als mijn request een vpe is dan is er vaak al
                // rekening gehouden met uitval"), so no extra for it on this offer.
                var variantAttrition = attritionQuantity > 0 && IsWholePackages(variant, requestedQuantity) ? 0 : attritionQuantity;
                if (variantAttrition != attritionQuantity)
                    Log($"Regel {line.Id}: {adapter.SupplierCode} {variant.SupplierPartNumber}: aanvraag {requestedQuantity} = " +
                        $"{requestedQuantity / variant.PackagingQuantity}x {variant.PackagingType} van {variant.PackagingQuantity}, geen extra voor uitval");

                var offer = BuildVariantOffer(adapter.SupplierCode, line, supplierPartNumber, confidence, policy,
                    requestedQuantity, variantAttrition, maxUnitCost, pricing, availability, variant);
                offers.Add(offer);

                // Full reels + rest from another variant of this supplier (18 nov 2026).
                var combination = CombinationOfferBuilder.TryBuild(offer, variant, packagingOptions, requestedQuantity + variantAttrition,
                    policy, originalReelRequired, maxUnitCost);
                if (combination != null)
                    offers.Add(combination);
            }

            return offers;
        }

        /// <summary>The requested total is exactly 1 or more whole packages of a closed packaging (reel, tray, tube).</summary>
        public static bool IsWholePackages(SupplierPackagingOption variant, int requestedQuantity) =>
            variant != null
            && (variant.PackagingType == PackagingType.OriginalReel || variant.PackagingType == PackagingType.Tray || variant.PackagingType == PackagingType.Tube)
            && variant.PackagingQuantity > 1
            && requestedQuantity >= variant.PackagingQuantity
            && requestedQuantity % variant.PackagingQuantity == 0;

        private static SupplierOffer BuildVariantOffer(
            string supplierCode, PurchaseRequestLine line, string supplierPartNumber, MatchConfidence confidence, PackagingPolicy policy,
            int requestedQuantity, int attritionQuantity, decimal? maxUnitCost, SupplierPricing pricing, SupplierAvailability availability, SupplierPackagingOption variant)
        {
            var neededQuantity = requestedQuantity + attritionQuantity;
            var ownPriceBreaks = variant?.PriceBreaks != null && variant.PriceBreaks.Count > 0 ? variant.PriceBreaks : null;

            var minimumOrderQuantity = variant != null && variant.MinimumOrderQuantity > 0
                ? variant.MinimumOrderQuantity
                : ownPriceBreaks?.Min(pb => pb.BreakQuantity) ?? pricing.MinimumOrderQuantity;

            // Only a full (original) reel rounds up to whole reels; cut tape, re-reel, tray and tube
            // are sold per piece above the MOQ.
            int orderMultiple;
            if (variant != null && variant.PackagingType == PackagingType.OriginalReel && variant.PackagingQuantity > 0)
                orderMultiple = variant.PackagingQuantity;
            else if (ownPriceBreaks != null)
                orderMultiple = variant.OrderMultiple > 1 ? variant.OrderMultiple : 1;
            else
                orderMultiple = Math.Max(pricing.OrderMultiple, 1);

            var orderedQuantity = QuantityCalculator.CalculateOrderedQuantity(neededQuantity, orderMultiple, minimumOrderQuantity);
            var unitPrice = PriceAt(ownPriceBreaks ?? pricing.PriceBreaks, orderedQuantity) ?? pricing.UnitPrice;
            var reelingFee = variant?.ReelingFee ?? 0m;
            var landedCost = LandedCostCalculator.Calculate(orderedQuantity, unitPrice, reelingFee, shippingCost: 0m, tax: 0m);
            var surplusQuantity = Math.Max(orderedQuantity - neededQuantity, 0);
            var comparisonCost = PackagingRules.CalculateComparisonCost(
                landedCost, surplusQuantity, maxUnitCost ?? unitPrice, policy?.SurplusPenaltyFactor ?? 0m);

            return new SupplierOffer
            {
                PurchaseRequestLineId = line.Id,
                SupplierCode = supplierCode,
                SupplierPartNumber = string.IsNullOrWhiteSpace(variant?.SupplierPartNumber) ? supplierPartNumber : variant.SupplierPartNumber,
                Manufacturer = line.Manufacturer,
                ManufacturerPartNumber = line.ManufacturerPartNumber,
                RequestedQuantity = requestedQuantity,
                OfferedQuantity = orderedQuantity,
                AttritionQuantity = attritionQuantity,
                SurplusQuantity = surplusQuantity,
                UnitPrice = unitPrice,
                Currency = pricing.Currency ?? "EUR",
                TotalPrice = orderedQuantity * unitPrice,
                MinimumOrderQuantity = minimumOrderQuantity,
                OrderMultiple = orderMultiple,
                PackagingType = variant?.PackagingType ?? PackagingType.Any,
                PackagingQuantity = variant?.PackagingQuantity ?? 0,
                ReelType = variant?.ReelType,
                ReelingFee = reelingFee,
                // A variant's own stock where the supplier reports it (DigiKey per package type),
                // otherwise the part's overall availability.
                AvailableQuantity = variant != null && variant.AvailableQuantity > 0 ? variant.AvailableQuantity : availability.AvailableQuantity,
                LeadTimeDays = availability.LeadTimeDays,
                EstimatedDeliveryDate = availability.EstimatedDeliveryDate,
                ShippingCost = 0m,
                Tax = 0m,
                LandedCost = landedCost,
                ComparisonCost = comparisonCost,
                MatchConfidence = confidence,
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            };
        }

        private static decimal? PriceAt(IReadOnlyCollection<PriceBreak> priceBreaks, int quantity) =>
            CombinationOfferBuilder.PriceAt(priceBreaks, quantity);

        private async Task RecomputeRequestStatusIfFullySelectedAsync(int purchaseRequestId)
        {
            var request = await _purchaseRequestRepository.GetByIdAsync(purchaseRequestId);
            if (request == null || request.Lines.Count == 0) return;

            foreach (var requestLine in request.Lines)
            {
                var selection = await _selectionRepository.GetByLineIdAsync(requestLine.Id);
                if (selection == null) return;
            }

            await _purchaseRequestRepository.UpdateStatusAsync(purchaseRequestId, PurchaseRequestStatus.ReadyToOrder);
            await _auditLogger.LogAsync("PurchaseRequest", purchaseRequestId.ToString(), "ALL_LINES_SELECTED", "Success");
        }

        /// <summary>
        /// False: PlaceOrdersAsync refuses to run (no MAX PO, nothing sent to a supplier). Set from
        /// App.config "Ordering.Enabled" (17 nov 2026: test search/select against real data first).
        /// Default true here so tests and other callers are unaffected; the app passes the config value.
        /// </summary>
        public bool OrderingEnabled { get; set; } = true;

        /// <summary>
        /// Cross-process lock around placing orders (web app plan, 18 nov 2026): with the desktop and
        /// the web app side by side, two people could press "Place Order" for the same bundle at once.
        /// Inside the lock the candidates are gathered fresh from the database, so the second one sees
        /// the first one's PO lines and orders nothing twice. Null (tests) = no lock.
        /// </summary>
        public IAppLock OrderLock { get; set; }

        /// <summary>
        /// The supplier's order method from Settings (30 nov 2026), set by ProcurementServices. Null
        /// (tests) = OrderMethods.DefaultFor.
        /// </summary>
        public Func<string, Task<OrderMethod>> OrderMethodOf { get; set; }

        private const string PlaceOrdersLockName = "Procurement.PlaceOrders";
        private static readonly TimeSpan PlaceOrdersLockTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Spec correction, aug 2026: placing orders is decoupled from sourcing/approval, and no
        /// longer one PO per line — it's grouped by supplier (never by project/customer, that's not
        /// how this business buys), one PO per supplier, exactly matching MAX's own PurchaseOrder
        /// concept (see PurchaseOrder.cs). Gathers every line of the given requests that has a
        /// SupplierSelection but isn't on a PO yet, groups those by SupplierCode, and places one
        /// (possibly multi-line, possibly multi-request) PO per group.
        /// </summary>
        public async Task<PlaceOrdersResult> PlaceOrdersAsync(IReadOnlyList<int> purchaseRequestIds, string user)
        {
            if (!OrderingEnabled)
                throw new InvalidOperationException(
                    "Bestellen staat uit (App.config: Ordering.Enabled = false). Er is geen order geplaatst.");

            var orderLock = OrderLock == null ? null : await OrderLock.AcquireAsync(PlaceOrdersLockName, PlaceOrdersLockTimeout);
            try
            {
                return await PlaceOrdersCoreAsync(purchaseRequestIds, user);
            }
            finally
            {
                orderLock?.Dispose();
            }
        }

        private async Task<PlaceOrdersResult> PlaceOrdersCoreAsync(IReadOnlyList<int> purchaseRequestIds, string user)
        {
            var result = new PlaceOrdersResult();
            var candidates = await GatherOrderCandidatesAsync(purchaseRequestIds);

            if (candidates.Count == 0)
            {
                await _auditLogger.LogAsync("PurchaseOrder", "-", "PLACE_ORDERS_NOTHING_TO_DO", "Success", userOrSystem: user);
                return result;
            }

            foreach (var group in candidates.GroupBy(c => c.Offer.SupplierCode))
            {
                result.Orders.Add(await PlaceSupplierPurchaseOrderAsync(group.Key, group.ToList(), user));
            }

            foreach (var requestId in candidates.Select(c => c.Line.PurchaseRequestId).Distinct())
            {
                await RecomputeRequestStatusAfterOrderPlacementAsync(requestId);
            }
            return result;
        }

        /// <summary>
        /// Read-only preview of which supplier(s) PlaceOrdersAsync would actually place orders
        /// against for this same selection — used by MainForm to decide, before placing anything,
        /// whether to show Farnell's ship-to-address picker (user request, 21 okt 2026). Shares
        /// PlaceOrdersAsync's own candidate-gathering so the two can never disagree about what
        /// counts as "about to be ordered".
        /// </summary>
        public async Task<IReadOnlyList<string>> PreviewSupplierCodesForOrderAsync(IReadOnlyList<int> purchaseRequestIds)
        {
            var candidates = await GatherOrderCandidatesAsync(purchaseRequestIds);
            return candidates.Select(c => c.Offer.SupplierCode).Distinct().ToList();
        }

        /// <summary>
        /// The lines one supplier would get for this selection, bundled the same way as the order itself.
        /// Farnell needs them in its cart before it gives the ship-to addresses (30 nov 2026).
        /// </summary>
        public async Task<IReadOnlyList<SupplierOrderRequestLine>> PreviewOrderLinesAsync(IReadOnlyList<int> purchaseRequestIds, string supplierCode)
        {
            var items = (await GatherOrderCandidatesAsync(purchaseRequestIds))
                .Where(c => string.Equals(c.Offer.SupplierCode, supplierCode, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (items.Count == 0) return new List<SupplierOrderRequestLine>();
            return BuildBundledDraftLines(items)
                .GroupBy(l => l.SupplierPartNumber)
                .Select(g => new SupplierOrderRequestLine
                {
                    SupplierPartNumber = g.Key,
                    Quantity = g.Sum(l => l.Quantity),
                    UnitPrice = g.First().UnitPrice
                }).ToList();
        }

        private async Task<List<(PurchaseRequestLine Line, SupplierOffer Offer)>> GatherOrderCandidatesAsync(IReadOnlyList<int> purchaseRequestIds)
        {
            var candidates = new List<(PurchaseRequestLine Line, SupplierOffer Offer)>();

            foreach (var requestId in purchaseRequestIds)
            {
                var request = await _purchaseRequestRepository.GetByIdAsync(requestId);
                if (request == null) continue;

                foreach (var line in request.Lines)
                {
                    var selection = await _selectionRepository.GetByLineIdAsync(line.Id);
                    if (selection == null) continue;
                    if (await _purchaseOrderRepository.HasOrderForLineAsync(line.Id)) continue;

                    var offer = await _offerRepository.GetByIdAsync(selection.SelectedOfferId);
                    if (offer == null) continue;

                    candidates.Add((line, offer));
                }
            }

            // Sourcing per article (18 nov 2026): a bundle is always ordered whole, also when only one
            // of its requests is selected — otherwise that one line alone would get the full reel(s).
            var bundleKeys = candidates.Select(c => c.Offer.BundleKey).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
            foreach (var bundleKey in bundleKeys)
            {
                foreach (var sibling in await _offerRepository.GetByBundleKeyAsync(bundleKey))
                {
                    if (candidates.Any(c => c.Line.Id == sibling.PurchaseRequestLineId)) continue;
                    var selection = await _selectionRepository.GetByLineIdAsync(sibling.PurchaseRequestLineId);
                    if (selection == null || selection.SelectedOfferId != sibling.Id) continue;
                    if (await _purchaseOrderRepository.HasOrderForLineAsync(sibling.PurchaseRequestLineId)) continue;

                    var siblingLine = await _purchaseRequestRepository.GetLineByIdAsync(sibling.PurchaseRequestLineId);
                    if (siblingLine == null) continue;
                    var siblingOffer = await _offerRepository.GetByIdAsync(sibling.Id);
                    candidates.Add((siblingLine, siblingOffer));
                }
            }

            return candidates;
        }

        /// <summary>Spec §6 steps 9-11, now per supplier group instead of per line: ERP PO first (always, for every group), then the supplier-side submission (skipped as a manual process if the adapter doesn't support Ordering), then status reflected back to the ERP.</summary>
        private async Task<PlacedOrder> PlaceSupplierPurchaseOrderAsync(string supplierCode, List<(PurchaseRequestLine Line, SupplierOffer Offer)> items, string user)
        {
            var year = DateTime.UtcNow.Year;
            var sequence = await _purchaseOrderRepository.GetNextSequenceForYearAsync(year);
            var idempotencyKey = IdempotencyKeyGenerator.Generate(year, sequence, supplierCode);

            var draft = new PurchaseOrderDraft
            {
                SupplierCode = supplierCode,
                Currency = items[0].Offer.Currency,
                IdempotencyKey = idempotencyKey,
                Lines = BuildBundledDraftLines(items)
            };

            string erpPoNumber;
            try
            {
                erpPoNumber = await _erp.CreatePurchaseOrderAsync(draft);
                await _auditLogger.LogAsync("PurchaseOrder", erpPoNumber, "ERP_PO_CREATED", "Success", supplierCode,
                    requestPayload: $"Lines={items.Count}", userOrSystem: user);
            }
            catch (Exception ex)
            {
                await _auditLogger.LogAsync("PurchaseOrder", "-", "ERP_PO_CREATE_FAILED", "Error", supplierCode,
                    error: ex.Message, userOrSystem: user);
                throw;
            }

            // Order method per supplier (30 nov 2026, "Opzet: bestelmethode per leverancier"): the PO is
            // in MAX now (status Created). API: placed automatically; webshop and e-mail, or an API that
            // fails or doesn't exist: it stays Created and waits on "Handmatig te bestellen".
            var purchaseOrderId = (await _purchaseOrderRepository.GetByErpPoNumberAsync(erpPoNumber))?.Id ?? 0;
            var placed = new PlacedOrder { SupplierCode = supplierCode, ErpPoNumber = erpPoNumber };
            var method = OrderMethodOf != null ? await OrderMethodOf(supplierCode) : OrderMethods.DefaultFor(supplierCode);
            placed.Method = method;

            var adapter = _adapters.FirstOrDefault(a => a.SupplierCode == supplierCode);
            if (method != OrderMethod.Api || adapter == null || adapter.Capabilities.Ordering != CapabilityStatus.Supported)
            {
                var reason = method == OrderMethod.Api
                    ? "Bestelmethode API, maar deze leverancier heeft geen bestel-API; bestel handmatig."
                    : null;
                await _purchaseOrderRepository.SetOrderMethodAsync(purchaseOrderId, method, reason);
                await _auditLogger.LogAsync("PurchaseOrder", erpPoNumber, "SUPPLIER_ORDER_MANUAL", "ManualProcess", supplierCode,
                    responsePayload: $"OrderMethod={method}", error: reason, userOrSystem: user);
                placed.Error = reason;
                return placed;
            }
            await _purchaseOrderRepository.SetOrderMethodAsync(purchaseOrderId, OrderMethod.Api, null);

            var request = new SupplierOrderRequest
            {
                SupplierCode = supplierCode,
                ErpPoNumber = erpPoNumber,
                Currency = draft.Currency,
                // One supplier order line per supplier part number: a bundle of request lines for the
                // same article goes to the supplier as one line with the total (see OrderBundler).
                Lines = draft.Lines
                    .GroupBy(l => l.SupplierPartNumber)
                    .Select(g => new SupplierOrderRequestLine
                    {
                        SupplierPartNumber = g.Key,
                        Quantity = g.Sum(l => l.Quantity),
                        UnitPrice = g.First().UnitPrice,
                        PackagingType = PackagingTypeFor(items, g.Key)
                    }).ToList()
            };

            await _auditLogger.LogAsync("PurchaseOrder", erpPoNumber, "SUPPLIER_ORDER_SUBMITTING", "InProgress", supplierCode,
                requestPayload: DescribeOrderRequest(request), userOrSystem: user);

            SupplierOrderResult result;
            try
            {
                result = await adapter.CreateOrderAsync(request, idempotencyKey);
            }
            catch (Exception ex)
            {
                // The PO is in MAX already: it waits on "Handmatig te bestellen" with the reason, and
                // the other suppliers of this Place Order still go ahead (30 nov 2026).
                var error = ex is SupplierException se ? $"{se.ErrorCode}: {se.Message}" : ex.GetBaseException().Message;
                await _auditLogger.LogAsync("PurchaseOrder", erpPoNumber, "SUPPLIER_ORDER_FAILED", "Error",
                    supplierCode, error: error, userOrSystem: user);
                await _purchaseOrderRepository.SetOrderMethodAsync(purchaseOrderId, OrderMethod.Api, "API-order mislukt: " + error);
                placed.Error = "API-order mislukt: " + error;
                return placed;
            }

            var purchaseOrder = await _purchaseOrderRepository.GetByErpPoNumberAsync(erpPoNumber);
            await _purchaseOrderRepository.ApplySupplierOrderResultAsync(purchaseOrder.Id, result);
            await _auditLogger.LogAsync("PurchaseOrder", result.SupplierOrderNumber ?? erpPoNumber, "SUPPLIER_ORDER_CREATED",
                "Success", supplierCode, responsePayload: $"Status={result.Status}; OrderTotal={result.OrderTotal} {result.Currency}"
                    + (string.IsNullOrEmpty(result.Note) ? "" : "; " + result.Note));

            // The supplier's order number in MAX's Confirming field (Purchase_Order_Code.CONFRM_16), the
            // same as "Geplaatst" does for a manual order (30 nov 2026, Leen: "Ik krijg alleen geen gegevens
            // terug van Farnell in het veld Confirming"). The order is placed already, so a failure here
            // is only logged.
            //
            // A supplier without an order-status API (Farnell) never sends a confirmation later, so its
            // ship date comes from the offer right away (30 nov 2026, Leen: "De inkooporder in MAX staat
            // nu op 23-08-2027, maar Farnell geeft aan verzending zelfde dag"): today when in stock,
            // otherwise today + the offer's lead time, written like a confirmation (CURDUE_10 and the
            // "O "/"OP " marking in ORDREF_10). Suppliers with a status API get theirs from
            // "Process Order Confirmations" as before.
            if (!string.IsNullOrEmpty(result.SupplierOrderNumber))
            {
                purchaseOrder.SupplierOrderNumber = result.SupplierOrderNumber;
                try
                {
                    if (adapter.Capabilities.OrderStatus != CapabilityStatus.Supported)
                    {
                        var withLines = await _purchaseOrderRepository.GetByIdAsync(purchaseOrder.Id) ?? purchaseOrder;
                        withLines.SupplierOrderNumber = result.SupplierOrderNumber;
                        var today = DateTime.Today;
                        var confirmation = new SupplierOrderStatus
                        {
                            SupplierOrderNumber = result.SupplierOrderNumber,
                            Status = PurchaseOrderStatus.Confirmed,
                            ConfirmedAt = DateTime.UtcNow,
                            Lines = (withLines.Lines ?? new List<PurchaseOrderLine>())
                                .GroupBy(l => l.SupplierPartNumber)
                                .Select(g => new SupplierOrderStatusLine
                                {
                                    SupplierPartNumber = g.Key,
                                    ConfirmedQuantity = g.Sum(l => l.Quantity),
                                    EstimatedShipDate = today.AddDays(LeadTimeDaysFor(items, g.Key))
                                }).ToList()
                        };
                        await _erp.ApplyOrderConfirmationAsync(withLines, confirmation);
                        await _auditLogger.LogAsync("PurchaseOrder", erpPoNumber, "SUPPLIER_ORDER_DATE_FROM_OFFER", "Success", supplierCode,
                            responsePayload: string.Join(", ", confirmation.Lines.Select(l => $"{l.SupplierPartNumber}={l.EstimatedShipDate:yyyy-MM-dd}")),
                            userOrSystem: user);
                    }
                    else
                    {
                        await _erp.RecordSupplierOrderNumberAsync(purchaseOrder);
                    }
                }
                catch (Exception ex)
                {
                    await _auditLogger.LogAsync("PurchaseOrder", erpPoNumber, "ERP_SUPPLIER_ORDER_NUMBER_FAILED", "Error", supplierCode,
                        requestPayload: $"SupplierOrderNumber={result.SupplierOrderNumber}", error: ex.GetBaseException().Message, userOrSystem: user);
                }
            }

            await _erp.UpdatePurchaseOrderStatusAsync(erpPoNumber, result.Status.ToString());
            placed.PlacedAutomatically = true;
            placed.SupplierOrderNumber = result.SupplierOrderNumber;
            return placed;
        }

        /// <summary>Lead time of the offer(s) a part number was ordered from; 0 (in stock) when unknown.</summary>
        private static int LeadTimeDaysFor(List<(PurchaseRequestLine Line, SupplierOffer Offer)> items, string supplierPartNumber)
        {
            var days = items
                .Where(i => i.Offer.SupplierPartNumber == supplierPartNumber || i.Offer.RemainderSupplierPartNumber == supplierPartNumber)
                .Select(i => i.Offer.LeadTimeDays)
                .DefaultIfEmpty(0)
                .Max();
            return Math.Max(0, days);
        }

        /// <summary>
        /// "Geplaatst" on "Handmatig te bestellen" (30 nov 2026): Leen ordered on the webshop or e-mailed
        /// the PO from MAX and types the supplier's order number, and the confirmed delivery date when
        /// known. The order number goes to MAX (Purchase_Order_Code.CONFRM_16); with a date the PO counts
        /// as confirmed and the date goes to the MAX lines too, the same way as a confirmation from an
        /// API (ORDREF_10 "O "/"OP ", CURDUE_10).
        /// </summary>
        public async Task MarkPlacedManuallyAsync(int purchaseOrderId, string supplierOrderNumber, DateTime? confirmedDeliveryDate, string user)
        {
            if (!OrderingEnabled)
                throw new InvalidOperationException("Bestellen staat uit (Ordering.Enabled = false). Er is niets naar MAX geschreven.");
            var number = (supplierOrderNumber ?? string.Empty).Trim();
            if (number.Length == 0) throw new InvalidOperationException("Vul het ordernummer van de leverancier in.");
            if (number.Length > 15) throw new InvalidOperationException("Het ordernummer past niet in MAX (maximaal 15 tekens, Purchase_Order_Code.CONFRM_16).");

            var order = await _purchaseOrderRepository.GetByIdAsync(purchaseOrderId)
                ?? throw new InvalidOperationException("Deze order bestaat niet meer.");
            if (order.Status != PurchaseOrderStatus.Created)
                throw new InvalidOperationException($"Order {order.ErpPoNumber} is al {order.Status}.");

            await _purchaseOrderRepository.MarkPlacedAsync(purchaseOrderId, number, confirmedDeliveryDate?.Date);
            var placed = await _purchaseOrderRepository.GetByIdAsync(purchaseOrderId);

            if (confirmedDeliveryDate.HasValue)
            {
                var confirmation = new SupplierOrderStatus
                {
                    SupplierOrderNumber = number,
                    Status = PurchaseOrderStatus.Confirmed,
                    ConfirmedAt = DateTime.UtcNow,
                    Lines = placed.Lines
                        .GroupBy(l => l.SupplierPartNumber)
                        .Select(g => new SupplierOrderStatusLine
                        {
                            SupplierPartNumber = g.Key,
                            ConfirmedQuantity = g.Sum(l => l.Quantity),
                            EstimatedShipDate = confirmedDeliveryDate.Value.Date
                        }).ToList()
                };
                await _erp.ApplyOrderConfirmationAsync(placed, confirmation);
            }
            else
            {
                await _erp.RecordSupplierOrderNumberAsync(placed);
            }

            await _auditLogger.LogAsync("PurchaseOrder", order.ErpPoNumber, "SUPPLIER_ORDER_PLACED_MANUALLY", "Success", order.SupplierCode,
                responsePayload: $"SupplierOrderNumber={number}; ConfirmedDeliveryDate={confirmedDeliveryDate:yyyy-MM-dd}", userOrSystem: user);
        }

        /// <summary>"Annuleren" on "Handmatig te bestellen": not ordered at the supplier. The PO in MAX stays; remove it there.</summary>
        public async Task CancelManualOrderAsync(int purchaseOrderId, string user)
        {
            var order = await _purchaseOrderRepository.GetByIdAsync(purchaseOrderId)
                ?? throw new InvalidOperationException("Deze order bestaat niet meer.");
            if (order.Status != PurchaseOrderStatus.Created)
                throw new InvalidOperationException($"Order {order.ErpPoNumber} is al {order.Status}.");
            await _purchaseOrderRepository.UpdateStatusAsync(purchaseOrderId, PurchaseOrderStatus.Cancelled);
            await _auditLogger.LogAsync("PurchaseOrder", order.ErpPoNumber, "SUPPLIER_ORDER_CANCELLED", "Success", order.SupplierCode, userOrSystem: user);
        }

        /// <summary>
        /// PO lines for one supplier group. Request lines with the same supplier part number are a
        /// bundle (user request, 16 nov 2026): their requested quantities are summed and rounded up to
        /// MOQ/order multiple once instead of per line, so 10 lines of 100 pieces with a 5000 MOQ
        /// become one reel of 5000, not ten. Draft lines stay per request line (local tracking), earliest
        /// required date first with the rounding surplus on it; MaxPurchaseOrderRepository and the
        /// supplier request below merge each bundle into one line with the total. A
        /// single line is a bundle of one, which gives the same quantity as its offer. Unit price: the
        /// price of the bundle's offer with the largest quantity (closest price break to the total).
        /// </summary>
        private static PackagingType PackagingTypeFor(List<(PurchaseRequestLine Line, SupplierOffer Offer)> items, string supplierPartNumber)
        {
            var main = items.FirstOrDefault(i => i.Offer.SupplierPartNumber == supplierPartNumber);
            if (main.Offer != null) return main.Offer.PackagingType;
            var rest = items.FirstOrDefault(i => i.Offer.RemainderSupplierPartNumber == supplierPartNumber);
            return rest.Offer?.RemainderPackagingType ?? PackagingType.Any;
        }

        private static List<PurchaseOrderDraftLine> BuildBundledDraftLines(List<(PurchaseRequestLine Line, SupplierOffer Offer)> items)
        {
            var result = new List<PurchaseOrderDraftLine>();

            // A combination offer (full reels + rest, 18 nov 2026) already holds the exact quantities:
            // per line, or per bundle of lines sourced together (BundleKey). Its reels and rest are
            // spread over the lines earliest required date first, surplus on the earliest line.
            foreach (var combination in items.Where(i => i.Offer.IsCombination).GroupBy(i => i.Offer.BundleKey ?? $"line:{i.Line.Id}"))
            {
                var members = combination
                    .OrderBy(i => i.Line.RequiredDate ?? DateTime.MaxValue)
                    .ThenBy(i => i.Line.Id)
                    .ToList();
                var offer = members[0].Offer;
                var pools = new[]
                {
                    (PartNumber: offer.SupplierPartNumber, Quantity: offer.MainQuantity, UnitPrice: offer.MainUnitPrice),
                    (PartNumber: offer.RemainderSupplierPartNumber, Quantity: offer.RemainderQuantity, UnitPrice: offer.RemainderUnitPrice)
                };

                var allocation = OrderBundler.AllocateAcrossPools(
                    members.Select(i => i.Line.RequestedQuantity + i.Offer.AttritionQuantity).ToList(),
                    pools.Select(pool => pool.Quantity).ToList());

                for (var n = 0; n < members.Count; n++)
                {
                    for (var p = 0; p < pools.Length; p++)
                    {
                        if (allocation[n][p] <= 0) continue;
                        result.Add(new PurchaseOrderDraftLine
                        {
                            PurchaseRequestLineId = members[n].Line.Id,
                            SupplierPartNumber = pools[p].PartNumber,
                            Quantity = allocation[n][p],
                            UnitPrice = pools[p].UnitPrice,
                            LineTotal = allocation[n][p] * pools[p].UnitPrice
                        });
                    }
                }
            }

            foreach (var bundle in items.Where(i => !i.Offer.IsCombination).GroupBy(i => i.Offer.SupplierPartNumber))
            {
                var members = bundle
                    .OrderBy(i => i.Line.RequiredDate ?? DateTime.MaxValue)
                    .ThenBy(i => i.Line.Id)
                    .ToList();
                var priceOffer = members.OrderByDescending(i => i.Offer.OfferedQuantity).First().Offer;
                var orderMultiple = members.Max(i => i.Offer.OrderMultiple);
                var minimumOrderQuantity = members.Max(i => i.Offer.MinimumOrderQuantity);

                var quantities = OrderBundler.AllocateQuantities(
                    // Each line's own attrition extra (17 nov 2026) is part of what it needs, before the
                    // bundle is rounded to MOQ/reel once.
                    members.Select(i => i.Line.RequestedQuantity + i.Offer.AttritionQuantity).ToList(), earliestIndex: 0, orderMultiple, minimumOrderQuantity);

                // Never less than the offer itself says (a quantity the user raised on the offer,
                // 18 nov 2026): the difference goes to the earliest line, like rounding surplus.
                var offerFloor = members.Where(i => !string.IsNullOrEmpty(i.Offer.BundleKey)).Select(i => i.Offer.OfferedQuantity).DefaultIfEmpty(0).Max();
                if (offerFloor > quantities.Sum())
                    quantities[0] += offerFloor - quantities.Sum();

                for (var n = 0; n < members.Count; n++)
                {
                    result.Add(new PurchaseOrderDraftLine
                    {
                        PurchaseRequestLineId = members[n].Line.Id,
                        SupplierPartNumber = bundle.Key,
                        Quantity = quantities[n],
                        UnitPrice = priceOffer.UnitPrice,
                        LineTotal = quantities[n] * priceOffer.UnitPrice
                    });
                }
            }

            return result;
        }

        /// <summary>
        /// "Orderbevestiging verwerken" (MainForm): checks every PO awaiting confirmation with its
        /// supplier, applies whatever comes back automatically (local tracking always, plus MAX's
        /// Confirming/Reference/duedate fields in real mode — see IErpConnector.
        /// ApplyOrderConfirmationAsync), and returns only the lines that need a human look —
        /// quantity/price deviating from what was ordered, or a delivery date confirmed later than
        /// requested. Everything else was already handled by the time this returns; there's nothing
        /// further to review for a "clean" confirmation. A PO whose adapter doesn't support
        /// OrderStatus, or that was never actually submitted to the supplier (no
        /// SupplierOrderNumber — e.g. a ManualProcess adapter), is skipped rather than attempted.
        /// </summary>
        public async Task<OrderConfirmationResult> ProcessOrderConfirmationsAsync(string user)
        {
            var result = new OrderConfirmationResult();
            var candidates = await _purchaseOrderRepository.GetAwaitingConfirmationAsync();

            foreach (var order in candidates)
            {
                var adapter = _adapters.FirstOrDefault(a => a.SupplierCode == order.SupplierCode);
                if (adapter == null || adapter.Capabilities.OrderStatus != CapabilityStatus.Supported)
                {
                    result.SkippedOrderCount++;
                    continue;
                }

                SupplierOrderStatus status;
                try
                {
                    status = await adapter.GetOrderStatusAsync(order.SupplierOrderNumber);
                }
                catch (SupplierException ex)
                {
                    await _auditLogger.LogAsync("PurchaseOrder", order.ErpPoNumber, "ORDER_CONFIRMATION_CHECK_FAILED", "Error",
                        order.SupplierCode, error: $"{ex.ErrorCode}: {ex.Message}", userOrSystem: user);
                    result.SkippedOrderCount++;
                    continue;
                }

                await _erp.ApplyOrderConfirmationAsync(order, status);
                result.CheckedOrderCount++;
                await _auditLogger.LogAsync("PurchaseOrder", order.ErpPoNumber, "ORDER_CONFIRMATION_APPLIED", "Success",
                    order.SupplierCode, responsePayload: $"Status={status.Status}", userOrSystem: user);

                foreach (var line in order.Lines)
                {
                    var statusLine = OrderBundler.ConfirmationForLine(status, order.Lines, line);
                    if (statusLine == null) continue;

                    var requestLine = await _purchaseRequestRepository.GetLineByIdAsync(line.PurchaseRequestLineId);

                    var exception = new OrderConfirmationException
                    {
                        ErpPoNumber = order.ErpPoNumber,
                        SupplierCode = order.SupplierCode,
                        SupplierPartNumber = line.SupplierPartNumber,
                        OrderedQuantity = line.Quantity,
                        ConfirmedQuantity = statusLine.ConfirmedQuantity,
                        OrderedUnitPrice = line.UnitPrice,
                        ConfirmedUnitPrice = statusLine.ConfirmedUnitPrice,
                        RequiredDate = requestLine?.RequiredDate,
                        ConfirmedShipDate = statusLine.EstimatedShipDate
                    };

                    if (exception.QuantityMismatch || exception.PriceMismatch || exception.DeliveryIsLate)
                        result.Exceptions.Add(exception);
                }
            }

            return result;
        }

        /// <summary>A request only moves to Ordered once every one of its lines is covered by a PO — a request whose ReadyToOrder lines only partially made it into this batch (the caller chose a subset) stays as-is instead of being marked done early.</summary>
        private async Task RecomputeRequestStatusAfterOrderPlacementAsync(int purchaseRequestId)
        {
            var request = await _purchaseRequestRepository.GetByIdAsync(purchaseRequestId);
            if (request == null || request.Lines.Count == 0) return;

            foreach (var requestLine in request.Lines)
            {
                if (!await _purchaseOrderRepository.HasOrderForLineAsync(requestLine.Id)) return;
            }

            await _purchaseRequestRepository.UpdateStatusAsync(purchaseRequestId, PurchaseRequestStatus.Ordered);
            await _auditLogger.LogAsync("PurchaseRequest", purchaseRequestId.ToString(), "ALL_LINES_ORDERED", "Success");
        }

        private static string DescribeOrderRequest(SupplierOrderRequest request)
        {
            var lines = string.Join(", ", request.Lines.Select(l => $"{l.SupplierPartNumber} x{l.Quantity} @ {l.UnitPrice}"));
            return $"ErpPoNumber={request.ErpPoNumber}; SupplierCode={request.SupplierCode}; Lines=[{lines}]";
        }
    }
}
