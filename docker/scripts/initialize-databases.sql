-- Run once in SSMS or sqlcmd before starting the external SQL Server stack.
-- The Compose migrator creates the application tables after this step.
USE [master];
SET NOCOUNT ON;

IF @@TRANCOUNT <> 0 OR (@@OPTIONS & 2) <> 0
    THROW 50000, 'Run this script in autocommit mode outside a transaction.', 1;
IF CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) < 15
    THROW 50001, 'Vigiloom requires SQL Server 2019 or later.', 1;

-- Set to 1 to configure pre-created databases too. This switches them to
-- SIMPLE recovery (no log backups) and enables automatic shrinking.
DECLARE @ConfigureExisting bit = 0;

DECLARE @Databases TABLE (Name sysname PRIMARY KEY);
INSERT INTO @Databases (Name) VALUES
    (N'Vigiloom'),
    (N'VigiloomIdentity'),
    (N'VigiloomResources'),
    (N'VigiloomNetwork'),
    (N'VigiloomHost'),
    (N'VigiloomObservability'),
    (N'VigiloomOperations'),
    (N'VigiloomSecurity');

DECLARE @Name sysname, @QuotedName nvarchar(258);
SELECT @Name = MIN(Name) FROM @Databases;
WHILE @Name IS NOT NULL
BEGIN
    SET @QuotedName = QUOTENAME(@Name);
    IF DB_ID(@Name) IS NOT NULL AND @ConfigureExisting = 0
        PRINT N'Skipping existing database ' + @QuotedName;
    ELSE
    BEGIN
        IF DB_ID(@Name) IS NULL
            EXEC (N'CREATE DATABASE ' + @QuotedName);

        IF EXISTS (SELECT 1 FROM sys.databases WHERE name = @Name AND compatibility_level < 150)
            EXEC (N'ALTER DATABASE ' + @QuotedName + N' SET COMPATIBILITY_LEVEL = 150');

        EXEC (N'ALTER DATABASE ' + @QuotedName + N' SET AUTO_SHRINK ON');
        EXEC (N'ALTER DATABASE ' + @QuotedName + N' SET RECOVERY SIMPLE');
        IF @Name = N'VigiloomHost'
            EXEC (N'ALTER DATABASE ' + @QuotedName + N' SET ALLOW_SNAPSHOT_ISOLATION ON');
        IF @Name IN (N'VigiloomHost', N'VigiloomNetwork')
            EXEC (N'ALTER DATABASE ' + @QuotedName + N' SET READ_COMMITTED_SNAPSHOT ON WITH NO_WAIT');
    END;
    SELECT @Name = MIN(Name) FROM @Databases WHERE Name > @Name;
END;

SELECT d.name, d.compatibility_level, d.recovery_model_desc, d.is_auto_shrink_on,
       d.snapshot_isolation_state_desc, d.is_read_committed_snapshot_on
FROM sys.databases AS d
JOIN @Databases AS target ON target.Name = d.name
ORDER BY d.name;
