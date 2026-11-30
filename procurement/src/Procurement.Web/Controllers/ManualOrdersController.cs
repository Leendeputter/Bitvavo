using System;
using System.Text;
using System.Threading.Tasks;
using System.Web.Mvc;
using Procurement.Services.Orders;
using Procurement.Web.Infrastructure;

namespace Procurement.Web.Controllers
{
    /// <summary>"Handmatig te bestellen" (Activity menu, 30 nov 2026); logic in <see cref="ManualOrdersScreenService"/>.</summary>
    public class ManualOrdersController : ProcurementControllerBase
    {
        private ManualOrdersScreenService Screen => new ManualOrdersScreenService(Services);

        [HttpGet]
        public ActionResult Index()
        {
            ViewBag.OrderingEnabled = Services.OrderingEnabled;
            return View();
        }

        [HttpGet]
        public async Task<ActionResult> List()
        {
            var rows = await Screen.GetOrdersAsync();
            return new JsonNetResult(new { rows, status = $"{rows.Count} order(s) handmatig te bestellen." });
        }

        /// <summary>The webshop upload file of one PO ("symbol;quantity" per line), as a download.</summary>
        [HttpGet]
        public async Task<ActionResult> UploadFile(int orderId)
        {
            var file = await Screen.GetUploadFileAsync(orderId);
            Log.Info("{0} downloadde het uploadbestand {1}", CurrentSession.UserName, file.FileName);
            return File(Encoding.UTF8.GetBytes(file.Content), "text/csv", file.FileName);
        }

        [HttpPost]
        public async Task<ActionResult> Placed(int orderId, string supplierOrderNumber, DateTime? confirmedDeliveryDate)
        {
            await Screen.MarkPlacedAsync(orderId, supplierOrderNumber, confirmedDeliveryDate);
            Log.Info("{0} meldde order {1} geplaatst: {2}", CurrentSession.UserName, orderId, supplierOrderNumber);
            return new JsonNetResult(new { status = $"Geplaatst met ordernummer {supplierOrderNumber?.Trim()}; het ordernummer staat in MAX." });
        }

        [HttpPost]
        public async Task<ActionResult> Cancel(int orderId)
        {
            await Screen.CancelAsync(orderId);
            Log.Info("{0} annuleerde order {1}", CurrentSession.UserName, orderId);
            return new JsonNetResult(new { status = "Order geannuleerd. Verwijder de inkooporder ook in MAX als die niet besteld wordt." });
        }
    }
}
