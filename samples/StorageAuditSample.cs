using Microsoft.Data.SqlClient;

namespace CdnVault.Samples;

/// <summary>
/// Standalone sanitized example of a read-only CLI diagnostic flag:
///   dotnet API.dll --storage-audit
/// Runs SELECT counts across document tables and dbo.MediaAssets, then exits
/// immediately without binding a web port or printing connection strings/secrets.
/// </summary>
public static class StorageAuditSample
{
    public static async Task RunAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        // 1. Verify target database & server safely (never print the connection string).
        await using (var infoCmd = new SqlCommand("SELECT DB_NAME(), @@SERVERNAME", conn))
        await using (var reader = await infoCmd.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                Console.WriteLine($"Database: {reader.GetString(0)} | Server: {reader.GetString(1)}");
            }
        }

        // 2. Summarize pointer vs legacy raw-byte rows across document tables.
        const string docSql = """
            SELECT TableName,
                   StorageType,
                   COUNT(*) AS ItemCount,
                   CAST(SUM(ByteLength) / 1048576.0 AS decimal(10, 2)) AS SizeMB
            FROM (
                SELECT 'CompanyDocuments' AS TableName,
                       CASE
                           WHEN Pointer LIKE 'cdn:%' THEN 'cdn'
                           WHEN FileData IS NOT NULL THEN 'sql_bytes'
                           ELSE 'other'
                       END AS StorageType,
                       ISNULL(DATALENGTH(FileData), 0) AS ByteLength
                FROM dbo.CompanyDocuments
                UNION ALL
                SELECT 'UserProfileDocuments' AS TableName,
                       CASE
                           WHEN Pointer LIKE 'cdn:%' THEN 'cdn'
                           WHEN FileData IS NOT NULL THEN 'sql_bytes'
                           ELSE 'other'
                       END AS StorageType,
                       ISNULL(DATALENGTH(FileData), 0) AS ByteLength
                FROM dbo.UserProfileDocuments
            ) AS Docs
            GROUP BY TableName, StorageType
            ORDER BY TableName, StorageType;
            """;

        Console.WriteLine();
        Console.WriteLine($"{"Table",-27}{"StorageType",-12}{"Count",9}{"SizeMB",12}");
        Console.WriteLine(new string('-', 60));

        await using (var docCmd = new SqlCommand(docSql, conn))
        await using (var r = await docCmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                Console.WriteLine($"{r.GetString(0),-27}{r.GetString(1),-12}{r.GetInt32(2),9}{r.GetDecimal(3),12:F2}");
            }
        }

        // 3. Summarize active/deleted and public/private distribution in dbo.MediaAssets.
        const string assetSql = """
            SELECT Status,
                   IsPublic,
                   COUNT(*) AS ItemCount
            FROM dbo.MediaAssets
            GROUP BY Status, IsPublic
            ORDER BY Status, IsPublic;
            """;

        Console.WriteLine();
        Console.WriteLine($"{"MediaAssets Status",-21}{"IsPublic",-10}{"Count",9}");
        Console.WriteLine(new string('-', 40));

        await using (var assetCmd = new SqlCommand(assetSql, conn))
        await using (var r = await assetCmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                Console.WriteLine($"{r.GetString(0),-21}{r.GetBoolean(1),-10}{r.GetInt32(2),9}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("Storage audit completed (read-only).");
    }
}
