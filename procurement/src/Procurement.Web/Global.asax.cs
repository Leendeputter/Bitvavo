using System;
using System.Data.Entity;
using System.Web;
using System.Web.Mvc;
using System.Web.Routing;
using NLog;
using Procurement.Data;
using Procurement.Services.Login;
using Procurement.Web.Infrastructure;

namespace Procurement.Web
{
    public class MvcApplication : HttpApplication
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();

        protected void Application_Start()
        {
            // Same as the desktop: the schema is managed by the upgrade script, EF never creates or
            // migrates anything. Without this EF6 would try its default initializer on first use.
            Database.SetInitializer<ProcurementDbContext>(null);

            // MaxSQL needs MAX's own log manager before the first call (see MaxLogin).
            MaxLogin.EnsureMaxLogging(WebAppSettings.LogFile, WebAppSettings.LogPath, WebAppSettings.DebugLogging);

            ConfigureLogging();

            GlobalFilters.Filters.Add(new HandleErrorAttribute());
            RouteConfig.RegisterRoutes(RouteTable.Routes);
        }

        private const string AppTargetName = "procurementWebFile";
        private static NLog.Targets.FileTarget _appTarget;
        private static bool _restoring;

        /// <summary>
        /// The web app's own log file, in the same folder as MAX's log (Logging.Path in Web.config).
        /// MAX's library replaces NLog's global configuration with its own when it (re)creates its log
        /// manager (19 nov 2026: after the MGR rights check was added, the web app's lines stopped
        /// appearing). So our file target is added to whatever configuration is active, now and every
        /// time it is swapped, instead of being set once and silently lost.
        /// </summary>
        private static void ConfigureLogging()
        {
            _appTarget = new NLog.Targets.FileTarget(AppTargetName)
            {
                FileName = System.IO.Path.Combine(WebAppSettings.LogPath, "Procurement.Web.${shortdate}.log"),
                Layout = "${longdate}|${level:uppercase=true}|${logger}|${message}${onexception:|${exception:format=tostring}}",
                MaxArchiveFiles = 30
            };

            var config = LogManager.Configuration ?? new NLog.Config.LoggingConfiguration();
            AddAppTarget(config);
            LogManager.Configuration = config;
            LogManager.ConfigurationChanged += (sender, e) =>
            {
                if (_restoring || e.ActivatedConfiguration == null) return;
                if (e.ActivatedConfiguration.FindTargetByName(AppTargetName) != null) return;
                _restoring = true;
                try
                {
                    AddAppTarget(e.ActivatedConfiguration);
                    LogManager.ReconfigExistingLoggers();
                    Log.Info("Logconfiguratie was vervangen (door MAX); Procurement-log opnieuw gekoppeld.");
                }
                finally
                {
                    _restoring = false;
                }
            };
        }

        private static void AddAppTarget(NLog.Config.LoggingConfiguration config)
        {
            config.AddTarget(_appTarget);
            // Only our own loggers (Procurement.*), so MAX's own lines stay in MAX's log.
            config.AddRule(WebAppSettings.DebugLogging ? LogLevel.Debug : LogLevel.Info, LogLevel.Fatal, _appTarget, "Procurement.*");
        }

        // Every request with its duration (30 nov 2026, Leen: login and Purchase Requests "blijven
        // regelmatig hangen"). A "start" without an "einde" is the request that hangs; all later
        // requests of the same browser wait for it, because ASP.NET runs one request per session
        // at a time. Static files are left out.
        private static readonly Logger RequestLog = LogManager.GetLogger("Procurement.Web.Requests");
        private const string RequestClockKey = "Procurement.RequestClock";

        private static bool IsStaticFile(HttpRequest request)
        {
            var path = request.AppRelativeCurrentExecutionFilePath ?? string.Empty;
            return path.StartsWith("~/Content/", StringComparison.OrdinalIgnoreCase)
                   || path.StartsWith("~/Scripts/", StringComparison.OrdinalIgnoreCase)
                   || path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase);
        }

        protected void Application_BeginRequest()
        {
            if (IsStaticFile(Request)) return;
            Context.Items[RequestClockKey] = System.Diagnostics.Stopwatch.StartNew();
            RequestLog.Info("start {0} {1}", Request.HttpMethod, Request.RawUrl);
        }

        protected void Application_PostAcquireRequestState()
        {
            // Time spent waiting for the session lock (another request of this browser still running).
            if (Context.Items[RequestClockKey] is System.Diagnostics.Stopwatch clock && clock.ElapsedMilliseconds > 2000)
                RequestLog.Warn("{0} {1} wachtte {2} ms op een ander verzoek van dezelfde browser", Request.HttpMethod, Request.RawUrl, clock.ElapsedMilliseconds);
        }

        protected void Application_EndRequest()
        {
            if (!(Context.Items[RequestClockKey] is System.Diagnostics.Stopwatch clock)) return;
            RequestLog.Info("einde {0} {1}: {2} ({3} ms)", Request.HttpMethod, Request.RawUrl, Response.StatusCode, clock.ElapsedMilliseconds);
        }

        protected void Application_Error()
        {
            var exception = Server.GetLastError();
            if (exception != null) Log.Error(exception, "Onverwachte fout in de web-app");
        }

        protected void Session_End()
        {
            // The per-user object graph holds an EF context; release it when the session expires.
            UserState.DisposeServices(Session);
        }
    }
}
