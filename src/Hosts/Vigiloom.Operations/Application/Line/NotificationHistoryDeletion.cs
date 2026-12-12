namespace Vigiloom.Operations.Application.Line;

internal static class NotificationHistoryDeletion
{
    // Deliveries store their first notification, not every member. Match the original packed
    // text before editing it. Each dispatch contains at most 100 consecutive notifications.
    internal const string RepackDeliveries = """
        -- Previously attempted mixed deliveries keep their exact retry payload. Some original
        -- notifications are already gone, so their remaining ownership is recorded explicitly.
        DECLARE @tracked TABLE (Id uniqueidentifier PRIMARY KEY, FirstKept uniqueidentifier, Members nvarchar(max));
        INSERT @tracked
        SELECT d.Id, TRY_CONVERT(uniqueidentifier, JSON_VALUE(s.Members,'$[0]')), s.Members
        FROM operations.LineDeliveries d WITH (UPDLOCK,HOLDLOCK)
        CROSS APPLY (
            SELECT CONCAT('[', STRING_AGG(QUOTENAME(m.value,'"'),',') WITHIN GROUP (ORDER BY CONVERT(int,m.[key])), ']') AS Members
            FROM OPENJSON(d.RemainingNotificationIds) m WHERE NOT EXISTS
                (SELECT 1 FROM @notices n WHERE n.Id=CONVERT(uniqueidentifier,m.value))
        ) s
        WHERE d.RemainingNotificationIds IS NOT NULL AND EXISTS
            (SELECT 1 FROM OPENJSON(d.RemainingNotificationIds) m JOIN @notices n ON n.Id=CONVERT(uniqueidentifier,m.value));
        DELETE d FROM operations.LineDeliveries d JOIN @tracked t ON t.Id=d.Id WHERE t.FirstKept IS NULL;
        UPDATE d SET NotificationId=t.FirstKept, RemainingNotificationIds=t.Members
            FROM operations.LineDeliveries d JOIN @tracked t ON t.Id=d.Id WHERE t.FirstKept IS NOT NULL;

        DECLARE @heads TABLE (Id uniqueidentifier PRIMARY KEY, RowId bigint);
        INSERT @heads
            SELECT DISTINCT n.Id, n.RowId FROM @notices removed CROSS APPLY
                (SELECT TOP (100) Id, RowId FROM operations.Notifications
                 WHERE RowId<=removed.RowId ORDER BY RowId DESC) n
            WHERE EXISTS (SELECT 1 FROM operations.LineDeliveries d WHERE d.NotificationId=n.Id);

        DECLARE @changes TABLE (Id uniqueidentifier PRIMARY KEY, FirstKept uniqueidentifier, Kept nvarchar(max), Members nvarchar(max));
        INSERT @changes
        SELECT d.Id, nextEntry.Id, packed.Kept, packed.Members
        FROM @heads h JOIN operations.LineDeliveries d WITH (UPDLOCK,HOLDLOCK) ON d.NotificationId=h.Id
        CROSS APPLY (
            SELECT STRING_AGG(p.Entry,NCHAR(10)+NCHAR(10)) WITHIN GROUP (ORDER BY p.RowId) AS Original,
                   STRING_AGG(CASE WHEN removed.Id IS NULL THEN p.Entry END,NCHAR(10)+NCHAR(10)) WITHIN GROUP (ORDER BY p.RowId) AS Kept,
                   MIN(CASE WHEN removed.Id IS NULL THEN p.RowId END) AS FirstKept,
                   CONCAT('[',STRING_AGG(CASE WHEN removed.Id IS NULL THEN QUOTENAME(CONVERT(nvarchar(36),p.Id),'"') END,',')
                       WITHIN GROUP (ORDER BY p.RowId),']') AS Members,
                   COUNT(removed.Id) AS RemovedCount
            FROM (
                SELECT q.*, SUM(DATALENGTH(q.Entry)+4) OVER (ORDER BY q.RowId ROWS UNBOUNDED PRECEDING)-4 AS Bytes
                FROM (
                    SELECT TOP (100) n.Id, n.RowId,
                           LEFT(raw.Entry, CASE WHEN UNICODE(SUBSTRING(raw.Entry,5000,1)) BETWEEN 55296 AND 56319
                                                THEN 4999 ELSE 5000 END) AS Entry
                    FROM operations.Notifications n
                    CROSS APPLY (SELECT CONCAT(CONVERT(nvarchar(max),n.Title),NCHAR(10),n.Detail) COLLATE Latin1_General_100_BIN2 AS Entry) raw
                    WHERE n.RowId>=h.RowId ORDER BY n.RowId
                ) q
            ) p LEFT JOIN @notices removed ON removed.Id=p.Id
            WHERE p.Bytes<=DATALENGTH(d.Text)
        ) packed
        LEFT JOIN operations.Notifications nextEntry ON nextEntry.RowId=packed.FirstKept
        WHERE d.RemainingNotificationIds IS NULL AND packed.RemovedCount>0 AND CONVERT(varbinary(max),packed.Original)=CONVERT(varbinary(max),d.Text);
        DELETE d FROM operations.LineDeliveries d JOIN @changes c ON c.Id=d.Id WHERE c.FirstKept IS NULL;
        UPDATE d SET NotificationId=c.FirstKept,
            Text=CASE WHEN d.FirstAttemptAt IS NULL AND d.CompletedAt IS NULL THEN c.Kept ELSE d.Text END,
            RemainingNotificationIds=CASE WHEN d.FirstAttemptAt IS NOT NULL OR d.CompletedAt IS NOT NULL THEN c.Members END
            FROM operations.LineDeliveries d JOIN @changes c ON c.Id=d.Id WHERE c.FirstKept IS NOT NULL;
        """;
}
