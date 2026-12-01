using System;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Data.Entity.Core.Objects;
using System.Data.Entity.Infrastructure;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Procurement.Core.Session;
using Procurement.Data;
using Procurement.UI.Composition;
using Procurement.UI.Forms;

namespace Procurement.UI
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            // TEMPORARY DIAGNOSTICS — remove once the LoginForm/MaxSQL crash is understood.
            // Logs *every* exception the moment it's thrown, including ones caught somewhere
            // (e.g. inside LoginForm's own try/catch) or thrown on a different thread than the
            // one running that try/catch — both of which would explain a crash dialog still
            // appearing even though LoginForm_Load's MaxSQL call is wrapped in try/catch.
            var diagnosticsLogPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "procurement-firstchance.log");
            AppDomain.CurrentDomain.FirstChanceException += (s, e) =>
            {
                try
                {
                    File.AppendAllText(diagnosticsLogPath,
                        $"{DateTime.Now:O} [thread {System.Threading.Thread.CurrentThread.ManagedThreadId}]\n{e.Exception}\n\n");
                }
                catch
                {
                    // Best-effort diagnostics only — never let logging itself crash the app.
                }
            };

            // Without this, an exception thrown after the first `await` inside an async-void
            // event handler (e.g. Load, SelectionChanged, Click) is rethrown on the UI
            // SynchronizationContext with no visible feedback — the form just appears to hang on
            // whatever status text was last set. Route it to a message box instead.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => MessageBox.Show(
                $"Onverwachte fout:\n\n{e.Exception}",
                "Onverwachte fout", MessageBoxButtons.OK, MessageBoxIcon.Error);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => MessageBox.Show(
                $"Onverwachte fout:\n\n{e.ExceptionObject}",
                "Onverwachte fout", MessageBoxButtons.OK, MessageBoxIcon.Error);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Mirrors UniPro2026's Program.cs: login (which resolves the MAX company + this
            // app's own "Unitron" connection string into ProcurementSession) runs before
            // anything that needs a database connection.
            using (var login = new LoginForm())
            {
                if (login.ShowDialog() != DialogResult.OK)
                    return;
            }

            // No EF6 migrations tooling — Add-Migration/Update-Database rely on the classic NuGet
            // install.ps1/init.ps1 script mechanism to register their PowerShell cmdlets in
            // Package Manager Console, which NuGet never runs for PackageReference-style projects
            // (every project in this solution, including this one). So "Add-Migration" is simply
            // not available here, no matter how Package Manager Console is opened — that's not a
            // missing Visual Studio component. Schema changes are instead reviewed as plain SQL
            // scripts (see README's "Database" section for how a future one gets generated/applied)
            // and are expected to already exist on the target database by the time the app runs;
            // this block only checks whether the current model's shape is already there and seeds
            // business-rule data — it never creates or alters tables itself.
            Database.SetInitializer<ProcurementDbContext>(null);

            using (var context = new ProcurementDbContext(ProcurementSession.SharedConnectionString))
            {
                // Table rename (30 nov 2026, Leen: "ik wil mijn tabelnamen allemaal hernoemen. Ze heten
                // nu Procurement_xxx. Ik wil ze hernoemen naar UniPro_Procurement_xxx"). A database that
                // still has the old names must not fall through to the clean-slate recreate below (that
                // would create new empty tables next to the old ones), so stop here and hand out the
                // rename script instead.
                bool needsRename;
                try
                {
                    needsRename = context.Database.SqlQuery<int>(
                        "SELECT CASE WHEN OBJECT_ID('dbo.Procurement_Supplier', 'U') IS NOT NULL"
                        + " AND OBJECT_ID('dbo.UniPro_Procurement_Supplier', 'U') IS NULL THEN 1 ELSE 0 END").Single() == 1;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        $"Kan geen verbinding maken met de Unitron-database. Controleer de connection string die is opgebouwd na het inloggen.\n\n{ex.Message}",
                        "Database-fout", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                if (needsRename)
                {
                    var scriptPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                        $"procurement-rename-unipro-{DateTime.Now:yyyyMMdd-HHmmss}.sql");
                    File.WriteAllText(scriptPath, RenameTablesSql);

                    MessageBox.Show(
                        "De Procurement-tabellen heten in deze database nog Procurement_xxx; deze versie verwacht UniPro_Procurement_xxx.\n\n"
                        + $"Er is een script gegenereerd op je bureaublad:\n{scriptPath}\n\n"
                        + "Het hernoemt alleen de tabellen en hun keys/indexen; alle gegevens blijven staan. "
                        + "Voer het uit in SQL Server Management Studio en start de app daarna opnieuw.",
                        "Tabellen hernoemen", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                bool schemaExists;
                try
                {
                    // Checking for a table's mere existence isn't enough to catch a schema that's
                    // out of date rather than missing outright — each past model change added a
                    // column to an already-existing table (aug-2026: PurchaseOrder+SupplierOrder
                    // merge added PurchaseOrder.SupplierCode; the DigiKey/Farnell credential storage
                    // added Supplier.ClientIdEncrypted; the MAX PO-write plumbing added
                    // PurchaseRequestLine.MaxLineNumber; order-confirmation processing added
                    // PurchaseOrderLine.MaxLineNumber/ConfirmedUnitPrice; sep-2026 added
                    // PurchaseOrder.CompanyId so POs are scoped per MAX company like PurchaseRequest
                    // already was; sep-2026 also added Supplier.AccountId/ContactName/.../CountryCode
                    // for the Ordering API's BuyerContact/ShippingContact, and — in a *later*, separate
                    // commit — Supplier.RefreshTokenEncrypted for that same feature's 3-legged OAuth.
                    // That second column genuinely needs its own probe below: a database that already
                    // had AccountId applied (from the earlier commit) passes the AccountId check and
                    // skips straight to SeedData without ever getting RefreshTokenEncrypted, which
                    // then blows up there with "Invalid column name" instead — CreateDatabaseScript()
                    // recreating the "whole current model" only helps if this check actually decides
                    // to run it. Lesson: every column ever added needs its own probe here, even ones
                    // added to a table another probe already covers, if they didn't ship in the same
                    // commit/schema-run. Checking for the newest column of each catches "never
                    // created" and "needs to be recreated for a reshaped model" with the same query.
                    schemaExists = context.Database.SqlQuery<int>(
                        "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_PurchaseOrder') AND name = 'CompanyId'"
                        + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_Supplier') AND name = 'AccountId'"
                        + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_Supplier') AND name = 'RefreshTokenEncrypted'"
                        + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_PurchaseRequestLine') AND name = 'MaxLineNumber'"
                        + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_PurchaseOrderLine') AND name = 'MaxLineNumber'")
                        .All(count => count > 0);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        $"Kan geen verbinding maken met de Unitron-database. Controleer de connection string die is opgebouwd na het inloggen.\n\n{ex.Message}",
                        "Database-fout", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                if (!schemaExists)
                {
                    // ObjectContext.CreateDatabaseScript() generates the CREATE TABLE/INDEX/FK DDL
                    // for the *current* Code First model directly from EF6 itself — no migrations
                    // tooling needed, and guaranteed to match the model exactly. It always emits a
                    // CREATE TABLE for every table in the model though (it's not a diff/ALTER tool),
                    // so every UniPro_Procurement_-prefixed table needs to be dropped first, even the ones
                    // whose shape didn't actually change — that's what SchemaRecreateCleanupSql does.
                    // The user reviews the full script in SSMS before running it, which is the actual
                    // goal here, not any particular tool.
                    var script = SchemaRecreateCleanupSql + ((IObjectContextAdapter)context).ObjectContext.CreateDatabaseScript();
                    var scriptPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                        $"procurement-schema-{DateTime.Now:yyyyMMdd-HHmmss}.sql");
                    File.WriteAllText(scriptPath, script);

                    MessageBox.Show(
                        "De UniPro_Procurement_-tabellen bestaan nog niet (of niet meer in de huidige vorm) in deze database.\n\n"
                        + $"Er is een script gegenereerd op je bureaublad:\n{scriptPath}\n\n"
                        + "Bekijk het script, voer het uit in SQL Server Management Studio, en start de app daarna opnieuw.\n\n"
                        + "Het script begint met het opruimen van alle bestaande UniPro_Procurement_-tabellen (schone lei, "
                        + "zoals eerder afgesproken voor deze fase) — dat is veilig om nog een keer te draaien tegen bv. "
                        + "Unitron_test, ook als die tabellen daar niet (allemaal) bestaan.",
                        "Schema aanmaken", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                // Packaging policy per component type + attrition rules (17 nov 2026): an additive
                // change, so instead of the clean-slate recreate above (which would also wipe the
                // supplier preferences/policies set in Settings) this writes a small ALTER/CREATE
                // script that keeps all existing data. Same review-in-SSMS flow.
                bool packagingUpgradeApplied;
                try
                {
                    packagingUpgradeApplied = context.Database.SqlQuery<int>(PackagingUpgradeProbeSql).All(count => count > 0);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Kan het databaseschema niet controleren.\n\n{ex.Message}",
                        "Database-fout", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                if (!packagingUpgradeApplied)
                {
                    var scriptPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                        $"procurement-upgrade-packaging-{DateTime.Now:yyyyMMdd-HHmmss}.sql");
                    File.WriteAllText(scriptPath, PackagingUpgradeSql);

                    MessageBox.Show(
                        "De database mist kolommen of tabellen voor het verpakkingsbeleid, de extra voor uitval, de combinatie-offers (hele reels + rest), het sourcen per artikel, de bestelmethode per leverancier of het DigiKey Billing Account.\n\n"
                        + $"Er is een upgrade-script gegenereerd op je bureaublad:\n{scriptPath}\n\n"
                        + "Dit script voegt alleen kolommen en een tabel toe (en verwijdert de oude kolom MinimumQuantity); "
                        + "bestaande gegevens blijven staan. Voer het uit in SQL Server Management Studio en start de app daarna opnieuw.",
                        "Schema bijwerken", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                SeedData.EnsureSeeded(context);

                // Supplier credentials live in the shared SharedSecrets database since 13 nov 2026
                // (same as UniPro). That database is created by UniPro's own migration
                // (2026-11-09_create-sharedsecrets-database.sql) — this app doesn't create it, it
                // only checks it's there and reachable, the same way the block above checks its own
                // tables.
                string sharedSecretsProblem = CheckSharedSecrets();
                if (sharedSecretsProblem != null)
                {
                    MessageBox.Show(
                        "De SharedSecrets-database (waar de supplier-credentials staan, gedeeld met UniPro) is niet bereikbaar.\n\n"
                        + "Deze wordt aangemaakt door UniPro's migratie 2026-11-09_create-sharedsecrets-database.sql, "
                        + "met daarna het handmatige rechten-script uit _manual-dba-steps voor de SQL-login van MAX. "
                        + "Zie de README, sectie \"Supplier-credentials\".\n\n"
                        + sharedSecretsProblem,
                        "SharedSecrets ontbreekt", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                var migrationMessages = LegacySupplierCredentialMigration.Run(context);
                if (migrationMessages.Count > 0)
                {
                    MessageBox.Show(string.Join("\n\n", migrationMessages),
                        "Supplier-credentials", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }

            var composition = new CompositionRoot();

            // ShellForm (just a menu bar) is the application root now, not MainForm itself — user
            // request, 20 okt 2026: MainForm being the literal Application.Run() form made it
            // uncloseable/unminimizable as a peer window, and meant it opened automatically instead
            // of only via the menu. See ShellForm's own class comment.
            Application.Run(new ShellForm(composition));
        }

        /// <summary>Null when SharedSecrets.dbo.AppSecrets and dbo.SecretAccess are both reachable, otherwise what went wrong.</summary>
        private static string CheckSharedSecrets()
        {
            try
            {
                using (var cn = new SqlConnection(ProcurementSession.SharedSecretsConnectionString))
                using (var cmd = new SqlCommand(
                    "SELECT COUNT(*) FROM sys.tables WHERE name IN ('AppSecrets', 'SecretAccess') AND schema_id = SCHEMA_ID('dbo')", cn))
                {
                    cn.Open();
                    var tableCount = (int)cmd.ExecuteScalar();
                    return tableCount == 2 ? null : "De database bestaat, maar dbo.AppSecrets en/of dbo.SecretAccess ontbreken.";
                }
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        // Procurement_xxx -> UniPro_Procurement_xxx (30 nov 2026). Same text as
        // procurement-rename-2026-11-30-unipro.sql in the project files.
        private const string RenameTablesSql = @"
-- Procurement: tabellen hernoemen van Procurement_xxx naar UniPro_Procurement_xxx (30 nov 2026).
-- Draaien op Unitron en op Unitron_test, elk een keer. Raakt alleen de eigen Procurement-tabellen,
-- niets in MAX. Veilig om opnieuw te draaien: wat al hernoemd is, wordt overgeslagen.
-- Hernoemt ook de primary keys, foreign keys, defaults en indexen waarvan de naam Procurement_ bevat.
-- Gegevens, rechten (GRANTs) en identity-waarden blijven gewoon staan.
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;

DECLARE @tables TABLE (Name SYSNAME);
INSERT INTO @tables (Name) VALUES
    ('Supplier'), ('SupplierCapability'), ('PurchaseRequest'), ('PurchaseRequestLine'),
    ('SupplierOffer'), ('SupplierOfferPackaging'), ('SupplierProduct'), ('SupplierProductMapping'),
    ('SupplierSelection'), ('ApprovalRequest'), ('PurchaseOrder'), ('PurchaseOrderLine'),
    ('PurchaseOrderDelivery'), ('Event'), ('SupplierPreference'), ('PackagingPolicy'),
    ('ApprovalPolicy'), ('AttritionRule');

-- Stop als een tabel onder beide namen bestaat: dan is er iets half gegaan en moet je eerst kijken.
IF EXISTS (SELECT 1 FROM @tables t
           WHERE OBJECT_ID('dbo.Procurement_' + t.Name, 'U') IS NOT NULL
             AND OBJECT_ID('dbo.UniPro_Procurement_' + t.Name, 'U') IS NOT NULL)
BEGIN
    DECLARE @both NVARCHAR(MAX) = N'';
    SELECT @both += t.Name + N' ' FROM @tables t
    WHERE OBJECT_ID('dbo.Procurement_' + t.Name, 'U') IS NOT NULL
      AND OBJECT_ID('dbo.UniPro_Procurement_' + t.Name, 'U') IS NOT NULL;
    RAISERROR(N'Deze tabellen bestaan zowel als Procurement_ als UniPro_Procurement_: %s. Er is niets hernoemd.', 16, 1, @both);
    ROLLBACK TRANSACTION;
    RETURN;
END

-- 1. Tabellen.
DECLARE @name SYSNAME, @old NVARCHAR(300), @new SYSNAME;
DECLARE c CURSOR LOCAL STATIC FOR
    SELECT t.Name FROM @tables t WHERE OBJECT_ID('dbo.Procurement_' + t.Name, 'U') IS NOT NULL;
OPEN c;
FETCH NEXT FROM c INTO @name;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @old = N'dbo.Procurement_' + @name;
    SET @new = N'UniPro_Procurement_' + @name;
    EXEC sp_rename @old, @new, 'OBJECT';
    PRINT N'Tabel ' + @old + N' -> dbo.' + @new;
    FETCH NEXT FROM c INTO @name;
END
CLOSE c; DEALLOCATE c;

-- 2. Constraints (PK, FK, default, unique, check) op de hernoemde tabellen.
--    EF noemt ze bv. [PK_dbo.Procurement_Supplier] en [FK_dbo.Procurement_A_dbo.Procurement_B_Col].
DECLARE @schema SYSNAME, @obj SYSNAME;
DECLARE k CURSOR LOCAL STATIC FOR
    SELECT SCHEMA_NAME(o.schema_id), o.name
    FROM sys.objects o
    JOIN sys.tables p ON p.object_id = o.parent_object_id
    WHERE o.type IN ('PK', 'F', 'D', 'UQ', 'C')
      AND p.name LIKE 'UniPro[_]Procurement[_]%'
      AND REPLACE(o.name, 'UniPro_Procurement_', '') LIKE '%Procurement[_]%';
OPEN k;
FETCH NEXT FROM k INTO @schema, @obj;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @old = QUOTENAME(@schema) + N'.' + QUOTENAME(@obj);
    SET @new = REPLACE(REPLACE(REPLACE(@obj, 'UniPro_Procurement_', CHAR(1)), 'Procurement_', 'UniPro_Procurement_'), CHAR(1), 'UniPro_Procurement_');
    EXEC sp_rename @old, @new, 'OBJECT';
    FETCH NEXT FROM k INTO @schema, @obj;
END
CLOSE k; DEALLOCATE k;

-- 3. Gewone indexen (geen PK/unique constraint) met Procurement_ in de naam.
--    EF's eigen indexen heten IX_<kolom> en blijven dus gewoon staan.
DECLARE @table SYSNAME, @index SYSNAME;
DECLARE x CURSOR LOCAL STATIC FOR
    SELECT t.name, i.name
    FROM sys.indexes i
    JOIN sys.tables t ON t.object_id = i.object_id
    WHERE t.name LIKE 'UniPro[_]Procurement[_]%'
      AND i.is_primary_key = 0 AND i.is_unique_constraint = 0 AND i.name IS NOT NULL
      AND REPLACE(i.name, 'UniPro_Procurement_', '') LIKE '%Procurement[_]%';
OPEN x;
FETCH NEXT FROM x INTO @table, @index;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @old = N'dbo.' + QUOTENAME(@table) + N'.' + QUOTENAME(@index);
    SET @new = REPLACE(REPLACE(REPLACE(@index, 'UniPro_Procurement_', CHAR(1)), 'Procurement_', 'UniPro_Procurement_'), CHAR(1), 'UniPro_Procurement_');
    EXEC sp_rename @old, @new, 'INDEX';
    FETCH NEXT FROM x INTO @table, @index;
END
CLOSE x; DEALLOCATE x;

COMMIT TRANSACTION;

-- Controle: dit moet leeg zijn.
SELECT name AS [nog met oude naam] FROM sys.tables WHERE name LIKE 'Procurement[_]%';
-- Views, procedures of synoniemen die zelf naar de oude namen verwijzen (verwacht: geen).
SELECT OBJECT_SCHEMA_NAME(m.object_id) + '.' + OBJECT_NAME(m.object_id) AS [verwijst nog naar Procurement_]
FROM sys.sql_modules m
WHERE REPLACE(m.definition, 'UniPro_Procurement_', '') LIKE '%Procurement[_]%';
GO
";

        private const string PackagingUpgradeProbeSql =
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_PackagingPolicy') AND name = 'SurplusPenaltyFactor'"
            + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_SupplierOffer') AND name = 'ComparisonCost'"
            + " UNION ALL SELECT COUNT(*) FROM sys.tables WHERE name = 'UniPro_Procurement_AttritionRule' AND schema_id = SCHEMA_ID('dbo')"
            + " UNION ALL SELECT CASE WHEN COL_LENGTH('dbo.UniPro_Procurement_PackagingPolicy', 'MinimumQuantity') IS NULL THEN 1 ELSE 0 END"
            + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_SupplierOffer') AND name = 'RemainderSupplierPartNumber'"
            + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_SupplierOffer') AND name = 'BundleKey'"
            + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_Supplier') AND name = 'OrderMethod'"
            + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_PurchaseOrder') AND name = 'LastOrderError'"
            + " UNION ALL SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.UniPro_Procurement_Supplier') AND name = 'BillingAccount'";

        // Additive upgrade for the packaging policy per component type (17 nov 2026). Every
        // statement is guarded, so running it twice is harmless. Column types match what EF's
        // CreateDatabaseScript() generates for the same model.
        private const string PackagingUpgradeSql = @"
IF COL_LENGTH('dbo.UniPro_Procurement_PackagingPolicy', 'ExceptionPriceThreshold') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_PackagingPolicy ADD ExceptionPriceThreshold DECIMAL(18, 4) NULL;
IF COL_LENGTH('dbo.UniPro_Procurement_PackagingPolicy', 'ExceptionPackaging') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_PackagingPolicy ADD ExceptionPackaging NVARCHAR(200) NULL;
IF COL_LENGTH('dbo.UniPro_Procurement_PackagingPolicy', 'SurplusPenaltyFactor') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_PackagingPolicy ADD SurplusPenaltyFactor DECIMAL(9, 4) NOT NULL
        CONSTRAINT DF_UniPro_Procurement_PackagingPolicy_SurplusPenaltyFactor DEFAULT 0.5;
IF COL_LENGTH('dbo.UniPro_Procurement_PackagingPolicy', 'MinimumQuantity') IS NOT NULL
    ALTER TABLE dbo.UniPro_Procurement_PackagingPolicy DROP COLUMN MinimumQuantity;
GO

IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'AttritionQuantity') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD AttritionQuantity INT NOT NULL
        CONSTRAINT DF_UniPro_Procurement_SupplierOffer_AttritionQuantity DEFAULT 0;
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'SurplusQuantity') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD SurplusQuantity INT NOT NULL
        CONSTRAINT DF_UniPro_Procurement_SupplierOffer_SurplusQuantity DEFAULT 0;
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'ComparisonCost') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD ComparisonCost DECIMAL(18, 4) NOT NULL
        CONSTRAINT DF_UniPro_Procurement_SupplierOffer_ComparisonCost DEFAULT 0;
GO

-- Combination offer: full reels + rest from another variant (18 nov 2026).
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'RemainderSupplierPartNumber') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD RemainderSupplierPartNumber NVARCHAR(100) NULL;
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'RemainderQuantity') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD RemainderQuantity INT NOT NULL
        CONSTRAINT DF_UniPro_Procurement_SupplierOffer_RemainderQuantity DEFAULT 0;
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'RemainderUnitPrice') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD RemainderUnitPrice DECIMAL(18, 4) NOT NULL
        CONSTRAINT DF_UniPro_Procurement_SupplierOffer_RemainderUnitPrice DEFAULT 0;
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'RemainderPackagingType') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD RemainderPackagingType INT NULL;
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'MainUnitPrice') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD MainUnitPrice DECIMAL(18, 4) NOT NULL
        CONSTRAINT DF_UniPro_Procurement_SupplierOffer_MainUnitPrice DEFAULT 0;
GO

-- Sourcing per article: offers of lines sourced together (18 nov 2026).
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'BundleKey') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD BundleKey NVARCHAR(32) NULL;
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'BundleLineCount') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD BundleLineCount INT NOT NULL
        CONSTRAINT DF_UniPro_Procurement_SupplierOffer_BundleLineCount DEFAULT 0;
IF COL_LENGTH('dbo.UniPro_Procurement_SupplierOffer', 'BundleNeededQuantity') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_SupplierOffer ADD BundleNeededQuantity INT NOT NULL
        CONSTRAINT DF_UniPro_Procurement_SupplierOffer_BundleNeededQuantity DEFAULT 0;
GO

-- Order method per supplier (30 nov 2026): API, webshop or e-mail from MAX; and on the PO the method
-- used, the confirmed delivery date and why an API order failed.
IF COL_LENGTH('dbo.UniPro_Procurement_Supplier', 'OrderMethod') IS NULL
BEGIN
    ALTER TABLE dbo.UniPro_Procurement_Supplier ADD OrderMethod INT NOT NULL
        CONSTRAINT DF_UniPro_Procurement_Supplier_OrderMethod DEFAULT 2;
END
IF COL_LENGTH('dbo.UniPro_Procurement_Supplier', 'OrderWebshopUrl') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_Supplier ADD OrderWebshopUrl NVARCHAR(500) NULL;
IF COL_LENGTH('dbo.UniPro_Procurement_PurchaseOrder', 'OrderMethod') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_PurchaseOrder ADD OrderMethod INT NULL;
IF COL_LENGTH('dbo.UniPro_Procurement_PurchaseOrder', 'ConfirmedDeliveryDate') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_PurchaseOrder ADD ConfirmedDeliveryDate DATETIME NULL;
IF COL_LENGTH('dbo.UniPro_Procurement_PurchaseOrder', 'LastOrderError') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_PurchaseOrder ADD LastOrderError NVARCHAR(1000) NULL;
GO
UPDATE dbo.UniPro_Procurement_Supplier SET OrderMethod = 0 WHERE SupplierCode IN ('DIGIKEY', 'FARNELL', 'MOUSER') AND OrderMethod = 2;
UPDATE dbo.UniPro_Procurement_Supplier SET OrderMethod = 1 WHERE SupplierCode = 'TME' AND OrderMethod = 2;
UPDATE dbo.UniPro_Procurement_Supplier SET OrderWebshopUrl = 'https://www.tme.eu/nl/' WHERE SupplierCode = 'TME' AND OrderWebshopUrl IS NULL;
GO

-- DigiKey BillingAccount, a different number than AccountId (1 dec 2026).
IF COL_LENGTH('dbo.UniPro_Procurement_Supplier', 'BillingAccount') IS NULL
    ALTER TABLE dbo.UniPro_Procurement_Supplier ADD BillingAccount NVARCHAR(50) NULL;
GO

IF OBJECT_ID('dbo.UniPro_Procurement_AttritionRule', 'U') IS NULL
    CREATE TABLE dbo.UniPro_Procurement_AttritionRule (
        Id INT IDENTITY(1, 1) NOT NULL,
        AppliesTo NVARCHAR(100) NOT NULL,
        MinUnitPrice DECIMAL(18, 4) NULL,
        MaxUnitPrice DECIMAL(18, 4) NULL,
        Percentage DECIMAL(9, 4) NOT NULL,
        MinimumExtra INT NOT NULL,
        CONSTRAINT [PK_dbo.UniPro_Procurement_AttritionRule] PRIMARY KEY (Id)
    );
GO
";

        // Every UniPro_Procurement_-prefixed table this app currently creates — dropped ahead of recreating
        // the schema from the current model. Needed even for tables whose shape didn't change,
        // because CreateDatabaseScript() always emits CREATE TABLE for the whole model (it's not an
        // ALTER/diff tool). Most recently needed by: the aug-2026 PurchaseOrder+SupplierOrder merge
        // (dropped UniPro_Procurement_SupplierOrder/UniPro_Procurement_SupplierOrderLine, reshaped
        // UniPro_Procurement_PurchaseOrder/UniPro_Procurement_PurchaseOrderLine, added
        // UniPro_Procurement_PurchaseOrderDelivery); and the DigiKey/Farnell credential storage (added
        // ClientIdEncrypted/ClientSecretEncrypted/ApiKeyEncrypted to UniPro_Procurement_Supplier) — same
        // clean-slate approach agreed for the earlier UniPro_Procurement_-prefix rename, now reused for
        // later schema churn during this prototype phase. Drops every foreign key touching one of
        // these tables first (by name, via sys.foreign_keys) instead of hand-ordering the DROP
        // TABLEs around their dependencies. Every statement is guarded so the same script can run
        // against a database that never had some/any of these tables (e.g. Unitron_test) without
        // failing.
        private const string SchemaRecreateCleanupSql = @"
DECLARE @oldTables TABLE (Name NVARCHAR(128));
INSERT INTO @oldTables (Name) VALUES
    ('UniPro_Procurement_Supplier'), ('UniPro_Procurement_SupplierCapability'), ('UniPro_Procurement_PurchaseRequest'),
    ('UniPro_Procurement_PurchaseRequestLine'), ('UniPro_Procurement_SupplierOffer'), ('UniPro_Procurement_SupplierOfferPackaging'),
    ('UniPro_Procurement_SupplierOrder'), ('UniPro_Procurement_SupplierOrderLine'), ('UniPro_Procurement_SupplierProduct'),
    ('UniPro_Procurement_SupplierProductMapping'), ('UniPro_Procurement_SupplierSelection'), ('UniPro_Procurement_ApprovalRequest'),
    ('UniPro_Procurement_PurchaseOrder'), ('UniPro_Procurement_PurchaseOrderLine'), ('UniPro_Procurement_PurchaseOrderDelivery'),
    ('UniPro_Procurement_Event'), ('UniPro_Procurement_SupplierPreference'), ('UniPro_Procurement_PackagingPolicy'),
    ('UniPro_Procurement_ApprovalPolicy'), ('UniPro_Procurement_AttritionRule');

DECLARE @dropFkSql NVARCHAR(MAX) = N'';
SELECT @dropFkSql += 'ALTER TABLE ' + QUOTENAME(SCHEMA_NAME(t.schema_id)) + '.' + QUOTENAME(t.name)
    + ' DROP CONSTRAINT ' + QUOTENAME(fk.name) + ';' + CHAR(13)
FROM sys.foreign_keys fk
JOIN sys.tables t ON fk.parent_object_id = t.object_id
WHERE t.name IN (SELECT Name FROM @oldTables)
   OR OBJECT_NAME(fk.referenced_object_id) IN (SELECT Name FROM @oldTables);
EXEC sp_executesql @dropFkSql;

DECLARE @dropTableSql NVARCHAR(MAX) = N'';
SELECT @dropTableSql += 'IF OBJECT_ID(''dbo.' + Name + ''', ''U'') IS NOT NULL DROP TABLE dbo.' + Name + ';' + CHAR(13)
FROM @oldTables;
EXEC sp_executesql @dropTableSql;
GO
";
    }
}
