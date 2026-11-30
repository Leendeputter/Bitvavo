using System;
using System.IO;
using Newtonsoft.Json.Linq;
using System.Web.Mvc;
using NLog;
using Procurement.Core.Session;
using Procurement.Services;
using Procurement.Web.Infrastructure;

namespace Procurement.Web.Controllers
{
    /// <summary>Base for every screen after login: the user's session and object graph, and errors as JSON for the grids.</summary>
    [RequireCompany]
    [ValidateAjaxAntiForgery]
    public abstract class ProcurementControllerBase : Controller
    {
        protected static readonly Logger Log = LogManager.GetCurrentClassLogger();

        protected UserSessionContext CurrentSession => UserState.GetSession(Session);
        protected ProcurementServices Services => UserState.GetServices(Session);

        protected override void OnActionExecuting(ActionExecutingContext filterContext)
        {
            base.OnActionExecuting(filterContext);
            var session = CurrentSession;
            if (session == null) return;
            ViewBag.UserName = session.UserName;
            ViewBag.CompanyName = session.CompanyName;
            ViewBag.TestMode = session.TestMode;
            ViewBag.OrderingEnabled = WebAppSettings.OrderingEnabled;
            ViewBag.HasBeheerAccess = HasBeheerAccess;
        }

        /// <summary>
        /// MGR User Security, which the Beheer menu needs (as on the desktop). Looked up once per
        /// login and kept in the session; it only hides the menu, App Secrets checks again itself.
        /// </summary>
        protected bool HasBeheerAccess
        {
            get
            {
                if (Session["HasBeheerAccess"] is bool cached) return cached;
                var services = Services;
                if (services == null) return false;

                // MAX's own rights check, limited to 15 s and logged (30 nov 2026: the first page after
                // login regularly never finished). Without an answer the Beheer menu stays hidden for
                // this login; App Secrets checks again itself.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var check = System.Threading.Tasks.Task.Run(() => Procurement.Services.Options.AppSecretsScreenService.HasAccess(services));
                bool hasAccess;
                if (check.Wait(TimeSpan.FromSeconds(15)))
                {
                    hasAccess = check.Result;
                    Log.Info("{0}: rechtencheck MAX (MGR User Security) = {1} ({2} ms)", CurrentSession?.UserName, hasAccess, clock.ElapsedMilliseconds);
                }
                else
                {
                    hasAccess = false;
                    Log.Error("{0}: rechtencheck MAX (MGR User Security) gaf na 15 s geen antwoord; Beheer-menu verborgen", CurrentSession?.UserName);
                }
                Session["HasBeheerAccess"] = hasAccess;
                return hasAccess;
            }
        }

        /// <summary>
        /// One property of the posted JSON body, read with Json.NET. Used for the Settings rows:
        /// MVC's own JSON binding can't put a whole number into a decimal property and would read
        /// decimals with the server's culture, so "0.5" could become 5.
        /// </summary>
        protected T FromBody<T>(string property)
        {
            var stream = Request.InputStream;
            stream.Position = 0;
            using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true, 4096, leaveOpen: true))
            {
                var body = JObject.Parse(reader.ReadToEnd());
                var token = body[property];
                return token == null || token.Type == JTokenType.Null ? default(T) : token.ToObject<T>();
            }
        }

        /// <summary>A failed grid call shows its message in the status line instead of a broken page, like the desktop's message box.</summary>
        protected override void OnException(ExceptionContext filterContext)
        {
            Log.Error(filterContext.Exception, "Fout bij {0} voor {1}", filterContext.HttpContext.Request.RawUrl, CurrentSession?.UserName);
            if (!filterContext.HttpContext.Request.IsAjaxRequest()) return;

            filterContext.Result = new JsonNetResult(new { error = MessageOf(filterContext.Exception) }, 500);
            filterContext.ExceptionHandled = true;
            filterContext.HttpContext.Response.TrySkipIisCustomErrors = true;
        }

        private static string MessageOf(Exception exception)
        {
            // The innermost error (20 nov 2026): Entity Framework's "An error occurred while executing the
            // command definition. See the inner exception for details." says nothing on its own; the
            // SQL Server error inside it does.
            var message = exception.GetBaseException().Message;
            // A supplier error says which supplier and which step; its inner exception (e.g. Json.NET's
            // "Unexpected character encountered...") alone doesn't (30 nov 2026).
            for (var e = exception; e != null; e = e.InnerException)
                if (e is Procurement.Core.Exceptions.SupplierException)
                {
                    message = e.Message;
                    break;
                }
            // The web has no schema check at start-up like the desktop's Program.cs (20 nov 2026: Leen got
            // "Invalid column name 'BundleKey'" in the web on a database the desktop never upgraded).
            if (message.StartsWith("Invalid column name", StringComparison.Ordinal) || message.StartsWith("Invalid object name 'dbo.UniPro_Procurement_", StringComparison.Ordinal))
            {
                if (message.StartsWith("Invalid object name 'dbo.UniPro_Procurement_", StringComparison.Ordinal))
                    message += " Heten de tabellen nog Procurement_xxx? Draai dan eerst het hernoem-script (procurement-rename-2026-11-30-unipro.sql).";
                message += " De Procurement-tabellen in deze database zijn nog niet bijgewerkt: start de desktop-app één keer " +
                           "in dezelfde modus (live of test) voor het upgradescript, of draai dat script in SSMS.";
            }
            return message;
        }
    }
}
