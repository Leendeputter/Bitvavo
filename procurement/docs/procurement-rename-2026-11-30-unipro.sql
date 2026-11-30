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
