using System.Collections.Generic;
using System.Linq;
using Procurement.Core.Enums;

namespace Procurement.Core.Models
{
    /// <summary>One PO of a Place Order run (30 nov 2026): in MAX, and placed automatically or waiting to be ordered by hand.</summary>
    public class PlacedOrder
    {
        public string SupplierCode { get; set; }
        public string ErpPoNumber { get; set; }
        public OrderMethod Method { get; set; }
        public bool PlacedAutomatically { get; set; }
        public string SupplierOrderNumber { get; set; }
        /// <summary>Why the API order didn't go through; null otherwise.</summary>
        public string Error { get; set; }
    }

    /// <summary>What ProcurementEngine.PlaceOrdersAsync did, for the message after Place Order.</summary>
    public class PlaceOrdersResult
    {
        public List<PlacedOrder> Orders { get; } = new List<PlacedOrder>();

        public int AutomaticCount => Orders.Count(o => o.PlacedAutomatically);
        public int ManualCount => Orders.Count(o => !o.PlacedAutomatically);

        public string Summary
        {
            get
            {
                if (Orders.Count == 0) return "Er was niets te bestellen.";
                var text = $"{Orders.Count} inkooporder(s) aangemaakt in MAX: {AutomaticCount} automatisch bij de leverancier geplaatst";
                if (ManualCount > 0) text += $", {ManualCount} handmatig te bestellen (Activity > Handmatig te bestellen)";
                text += ".";
                foreach (var failed in Orders.Where(o => o.Error != null))
                    text += $"\n{failed.SupplierCode} {failed.ErpPoNumber}: {failed.Error}";
                return text;
            }
        }
    }
}
