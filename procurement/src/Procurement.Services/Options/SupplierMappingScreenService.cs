using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Procurement.Core.Entities;
using Procurement.Core.Enums;
using Procurement.Data.Repositories;

namespace Procurement.Services.Options
{
    /// <summary>One mapping row, the columns of the desktop's SupplierMappingForm.</summary>
    public class SupplierMappingRow
    {
        public int Id { get; set; }
        public string ErpArticleId { get; set; }
        public string SupplierCode { get; set; }
        public string SupplierPartNumber { get; set; }
        public string Manufacturer { get; set; }
        public string ManufacturerPartNumber { get; set; }
        public string MatchConfidence { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    /// <summary>
    /// Supplier Mapping (spec §8.5): list the mappings, filter on match confidence, and mark one as
    /// Verified. Used by the web (19 nov 2026); same behaviour as the desktop's SupplierMappingForm.
    /// </summary>
    public class SupplierMappingScreenService
    {
        private readonly ProcurementServices _services;

        public SupplierMappingScreenService(ProcurementServices services)
        {
            _services = services ?? throw new ArgumentNullException(nameof(services));
        }

        /// <summary>The filter choices: "(all)" followed by every MatchConfidence.</summary>
        public static IReadOnlyList<string> FilterChoices =>
            new[] { "(all)" }.Concat(Enum.GetNames(typeof(MatchConfidence))).ToList();

        /// <summary><paramref name="confidence"/> null, empty or "(all)" shows every mapping.</summary>
        public async Task<IReadOnlyList<SupplierMappingRow>> GetMappingsAsync(string confidence)
        {
            MatchConfidence? filter = null;
            if (!string.IsNullOrEmpty(confidence) && Enum.TryParse(confidence, out MatchConfidence parsed))
                filter = parsed;

            var mappings = await _services.SupplierProductMappingRepository.GetAllAsync(filter);
            return mappings.Select(m => new SupplierMappingRow
            {
                Id = m.Id,
                ErpArticleId = m.ErpArticleId,
                SupplierCode = m.SupplierCode,
                SupplierPartNumber = m.SupplierPartNumber,
                Manufacturer = m.Manufacturer,
                ManufacturerPartNumber = m.ManufacturerPartNumber,
                MatchConfidence = m.MatchConfidence.ToString(),
                CreatedAt = m.CreatedAt
            }).ToList();
        }

        public async Task MarkVerifiedAsync(int mappingId)
        {
            var mapping = await _services.SupplierProductMappingRepository.GetByIdAsync(mappingId);
            if (mapping == null) return;
            await _services.SupplierProductMappingRepository.UpdateConfidenceAsync(mappingId, MatchConfidence.Verified);
            // Takes this code off the rejected list (30 nov 2026).
            await _services.AuditLogger.LogAsync("SupplierProductMapping", mappingId.ToString(), "MAPPING_VERIFIED", "Success",
                supplierCode: mapping.SupplierCode, responsePayload: $"SupplierPartNumber={mapping.SupplierPartNumber}", userOrSystem: _services.Session.UserName);
        }

        /// <summary>
        /// The mapping's code is a wrong match (30 nov 2026, Leen: "kun je die specifiek voor die afgewezen
        /// code overslaan? Mogelijk zijn andere matches wel correct"). The code is kept in the audit event
        /// MAPPING_REJECTED (RequestPayload = the code); sourcing searches again and skips every code
        /// rejected for this mapping. "Change Supplier Part Number" makes it Verified again.
        /// </summary>
        public async Task RejectAsync(int mappingId)
        {
            var mapping = await _services.SupplierProductMappingRepository.GetByIdAsync(mappingId);
            if (mapping == null) return;
            await RejectAsync(mapping, mapping.SupplierPartNumber);
        }

        /// <summary>
        /// Reject from the offer list (30 nov 2026, Leen: "Kun je de optie om een code af te wijzen direct
        /// inbouwen in het offer overzicht?"): the offer's code for this article at this supplier.
        /// </summary>
        public async Task RejectCodeAsync(string erpArticleId, string supplierCode, string supplierPartNumber)
        {
            var code = (supplierPartNumber ?? string.Empty).Trim();
            if (code.Length == 0) throw new InvalidOperationException("Deze offer heeft geen ordercode.");
            var repository = _services.SupplierProductMappingRepository;
            var mapping = await repository.FindAsync(erpArticleId, supplierCode)
                ?? await repository.AddAsync(new SupplierProductMapping
                {
                    ErpArticleId = erpArticleId,
                    SupplierCode = supplierCode,
                    SupplierPartNumber = code,
                    MatchConfidence = MatchConfidence.Rejected
                });
            await RejectAsync(mapping, code);
        }

        /// <summary>
        /// Verified from the offer list (30 nov 2026): this code becomes the article's mapping at this
        /// supplier, used without searching from then on.
        /// </summary>
        public async Task VerifyCodeAsync(string erpArticleId, string supplierCode, string supplierPartNumber)
        {
            var code = (supplierPartNumber ?? string.Empty).Trim();
            if (code.Length == 0) throw new InvalidOperationException("Deze offer heeft geen ordercode.");
            var repository = _services.SupplierProductMappingRepository;
            var mapping = await repository.FindAsync(erpArticleId, supplierCode);
            if (mapping == null)
                mapping = await repository.AddAsync(new SupplierProductMapping
                {
                    ErpArticleId = erpArticleId,
                    SupplierCode = supplierCode,
                    SupplierPartNumber = code,
                    MatchConfidence = MatchConfidence.Verified
                });
            else
                await repository.UpdatePartNumberAsync(mapping.Id, code);
            await _services.AuditLogger.LogAsync("SupplierProductMapping", mapping.Id.ToString(), "MAPPING_VERIFIED", "Success",
                supplierCode: supplierCode, responsePayload: $"SupplierPartNumber={code}", userOrSystem: _services.Session.UserName);
        }

        private async Task RejectAsync(SupplierProductMapping mapping, string code)
        {
            await _services.AuditLogger.LogAsync("SupplierProductMapping", mapping.Id.ToString(), SupplierProductMappingRepository.RejectedEvent, "Success",
                supplierCode: mapping.SupplierCode, requestPayload: code, userOrSystem: _services.Session.UserName);
            await _services.SupplierProductMappingRepository.UpdateConfidenceAsync(mapping.Id, MatchConfidence.Rejected);
        }

        /// <summary>
        /// Another order code for this article at this supplier (24 nov 2026, Leen: two Farnell codes in
        /// Part_Vendor, full reel and re-reel, "kan ik nu 1 van de 2 in de supplier mapping zetten?").
        /// A later Query never overwrites it: Part_Vendor only adds mappings that don't exist yet.
        /// </summary>
        public async Task ChangePartNumberAsync(int mappingId, string supplierPartNumber)
        {
            var code = (supplierPartNumber ?? string.Empty).Trim();
            if (code.Length == 0) throw new InvalidOperationException("Vul een ordercode in.");
            if (code.Length > 100) throw new InvalidOperationException("De ordercode is te lang (maximaal 100 tekens).");
            await _services.SupplierProductMappingRepository.UpdatePartNumberAsync(mappingId, code);
            await _services.AuditLogger.LogAsync("SupplierProductMapping", mappingId.ToString(), "MAPPING_PART_NUMBER_CHANGED", "Success",
                responsePayload: $"SupplierPartNumber={code}", userOrSystem: _services.Session.UserName);
        }
    }
}
