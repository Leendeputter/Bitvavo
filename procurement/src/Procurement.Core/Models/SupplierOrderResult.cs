using System;
using Procurement.Core.Enums;

namespace Procurement.Core.Models
{
    public class SupplierOrderResult
    {
        public bool Success { get; set; }
        public string SupplierOrderNumber { get; set; }
        public PurchaseOrderStatus Status { get; set; }
        public decimal OrderTotal { get; set; }
        public string Currency { get; set; }
        public DateTime SubmittedAt { get; set; }
        public SupplierErrorCode? ErrorCode { get; set; }
        public string ErrorMessage { get; set; }

        /// <summary>Free text for the audit log, e.g. Farnell's chosen shipping method and its price (30 nov 2026).</summary>
        public string Note { get; set; }
    }
}
