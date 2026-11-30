using System;
using System.Threading.Tasks;
using System.Web;
using System.Web.SessionState;
using Procurement.Core.Session;
using Procurement.Services;

namespace Procurement.Web.Infrastructure
{
    /// <summary>
    /// What one logged-in browser session holds: the chosen company/test mode (as a
    /// <see cref="UserSessionContext"/>) and that user's <see cref="ProcurementServices"/>. One object
    /// graph per user session, the web equivalent of the desktop's one per run, so EF change tracking
    /// and the supplier adapters' token caches work the same way. ASP.NET runs requests of one session
    /// one after another, so the graph is never used by two requests at once.
    /// </summary>
    public static class UserState
    {
        private static readonly NLog.Logger Log = NLog.LogManager.GetLogger("Procurement.Web.UserState");
        private const string SessionKey = "Procurement.Session";
        private const string ServicesKey = "Procurement.Services";

        public static UserSessionContext GetSession(HttpSessionStateBase session) =>
            session?[SessionKey] as UserSessionContext;

        public static void SignIn(HttpSessionStateBase session, UserSessionContext context)
        {
            DisposeServices(session);
            session[SessionKey] = context ?? throw new ArgumentNullException(nameof(context));
        }

        public static void SignOut(HttpSessionStateBase session)
        {
            DisposeServices(session);
            session.Remove(SessionKey);
        }

        /// <summary>The user's object graph, built on first use after login.</summary>
        public static ProcurementServices GetServices(HttpSessionStateBase session)
        {
            var context = GetSession(session) ?? throw new InvalidOperationException("Niet ingelogd.");
            if (session[ServicesKey] is ProcurementServices existing) return existing;
            // Built on a pool thread: the constructor blocks on an async database read (fine on the
            // desktop), which would deadlock on ASP.NET's request context. Logged and limited to 60 s
            // (30 nov 2026: "start GET /" right after login never ended).
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Log.Info("{0}: services opbouwen...", context.UserName);
            var build = Task.Run(() => new ProcurementServices(context, WebAppSettings.OrderingEnabled));
            if (!build.Wait(TimeSpan.FromSeconds(60)))
            {
                Log.Error("{0}: services opbouwen gaf na 60 s geen antwoord", context.UserName);
                throw new TimeoutException("Het opstarten (leveranciers en App Secrets lezen) duurt langer dan 60 s. Ververs de pagina om het opnieuw te proberen.");
            }
            var services = build.GetAwaiter().GetResult();
            Log.Info("{0}: services klaar ({1} ms)", context.UserName, clock.ElapsedMilliseconds);
            session[ServicesKey] = services;
            return services;
        }

        public static void DisposeServices(HttpSessionStateBase session)
        {
            session?.Remove("HasBeheerAccess"); // rights are per company, so looked up again after a new login
            if (session?[ServicesKey] is IDisposable services)
            {
                session.Remove(ServicesKey);
                services.Dispose();
            }
        }

        /// <summary>Overload for Global.asax's Session_End, which gets the non-"Base" session type.</summary>
        public static void DisposeServices(HttpSessionState session) =>
            DisposeServices(session == null ? null : new HttpSessionStateWrapper(session));
    }
}
