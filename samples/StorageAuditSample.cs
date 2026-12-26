using Microsoft.Data.SqlClient;

namespace CdnVault.Samples;

/// <summary>
/// Standalone sanitized example of a read-only CLI diagnostic flag:
///   dotnet API.dll --storage-audit
/// Runs SELECT counts only and exits without binding a web port or printing secrets.
/// </summary>
public static class StorageAuditSample
{
    public static async Task RunAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        // Verify target database & server safely (never print the connection string).
        await using (var infoCmd = new SqlCommand("SELECT DB_NAME(), @@SERVERNAME", conn))
        await using (var reader = await infoCmd.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                Console.WriteLine($"Database: {reader.GetString(0)} | Server: {reader.GetString(1)}");
            }
        }

        const string sql = """
            SELECT
                CASE
                    WHEN FilePath LIKE 'cdn:%' THEN 'cdn'
                    WHEN FileData IS NOT NULL  THEN 'sql_bytes'
                    ELSE 'other'
                END AS StorageType,
                COUNT(*) AS ItemCount,
                CAST(SUM(ISNULL(DATALENGTH(FileData), 0)) / 1048576.0 AS decimal(10, 2)) AS SizeMB
            FROM dbo.UserProfileDocuments
            GROUP BY
                CASE
                    WHEN FilePath LIKE 'cdn:%' THEN 'cdn'
                    WHEN FileData IS NOT NULL  THEN 'sql_bytes'
                    ELSE 'other'
                END;
            """;

        Console.WriteLine();
        Console.WriteLine($"{"StorageType",-14} {"Count",8} {"SizeMB",10}");
        Console.WriteLine(new string('-', 34));

        await using var cmd = new SqlCommand(sql, conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            Console.WriteLine($"{r.GetString(0),-14} {r.GetInt32(1),8} {r.GetDecimal(2),10:F2}");
        }

        Console.WriteLine();
        Console.WriteLine("Storage audit completed (read-only).");
    }
}
