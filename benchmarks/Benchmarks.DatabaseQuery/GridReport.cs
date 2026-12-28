using System.Globalization;
using Npgsql;

namespace Benchmarks.DatabaseQuery;

internal static class GridReport
{
    public static async Task WriteDatabaseInfoAsync(string connection, string output)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT indexdef FROM pg_indexes
            WHERE (schemaname = 'cms' AND tablename IN
              ('posts', 'post_types', 'post_meta_values', 'post_post_categories_entity',
               'post_categories', 'post_statuses'))
              OR (schemaname = 'core' AND tablename = 'users')
              OR (schemaname = 'public' AND tablename = 'meta_fields')
              OR schemaname = 'content'
            ORDER BY schemaname, tablename, indexname
            """, db);
        using var writer = new StreamWriter(Path.Combine(output, "indexes.txt"));
        writer.WriteLine($"PostgreSQL {db.ServerVersion}, .NET {Environment.Version}, {Environment.OSVersion}");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) writer.WriteLine(reader.GetString(0));
    }

    public static async Task ExplainAsync(string connection, string output, string name, List<NpgsqlCommand> commands)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await new NpgsqlCommand("SET TRANSACTION READ ONLY", db, transaction).ExecuteNonQueryAsync();
        using var writer = new StreamWriter(Path.Combine(output, name + ".txt"));
        foreach (var command in commands)
        {
            await using var owned = command;
            writer.WriteLine(command.CommandText);
            command.Connection = db;
            command.Transaction = transaction;
            command.CommandText = "EXPLAIN (ANALYZE, BUFFERS) " + command.CommandText;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) writer.WriteLine(reader.GetString(0));
            writer.WriteLine();
        }
    }

    public static void Summarize(string output)
    {
        var lines = File.ReadAllLines(Path.Combine(output, "samples.csv"));
        var names = lines[0].Split(',');
        using var writer = new StreamWriter(Path.Combine(output, "summary.csv"));
        writer.WriteLine("case,n,metric,p50,p95");
        foreach (var group in lines.Skip(1).Select(line => line.Split(',')).GroupBy(row => row[0]))
        {
            for (var column = 2; column < names.Length; column++)
            {
                if (group.Key != "cold" && column is >= 7 and <= 9) continue;
                var values = group.Select(row => double.Parse(row[column], CultureInfo.InvariantCulture)).Order().ToArray();
                double Percentile(double p) => values[(int)Math.Ceiling(values.Length * p) - 1];
                writer.WriteLine(FormattableString.Invariant(
                    $"{group.Key},{values.Length},{names[column]},{Percentile(0.5):F3},{Percentile(0.95):F3}"));
            }
        }
        Console.WriteLine($"Grid results: {output}");
    }
}
