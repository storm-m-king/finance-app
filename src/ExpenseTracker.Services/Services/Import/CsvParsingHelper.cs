using System.Globalization;
using CsvHelper;
using CsvHelper.Configuration;

namespace ExpenseTracker.Services.Services.Import;

internal static class CsvParsingHelper
{
    /// <summary>
    /// Maximum number of rows to parse from a single CSV file.
    /// Bank statements rarely exceed 10K transactions per file.
    /// </summary>
    private const int MaxRowCount = 50_000;

    /// <summary>
    /// Maximum length of any single field value (characters).
    /// </summary>
    private const int MaxFieldLength = 4_096;

    public static async Task<IReadOnlyList<IDictionary<string, string>>> ReadRowsAsync(
        string filePath,
        CancellationToken ct = default)
    {
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HasHeaderRecord = true,
            IgnoreBlankLines = true,
            TrimOptions = TrimOptions.Trim,
            BadDataFound = null,        
            MissingFieldFound = null    
        };

        using var stream = File.OpenRead(filePath);
        using var reader = new StreamReader(stream);
        using var csv = new CsvReader(reader, config);

        var rows = new List<IDictionary<string, string>>();

        if (!await csv.ReadAsync().ConfigureAwait(false))
            return rows;

        csv.ReadHeader();
        var headers = csv.HeaderRecord ?? Array.Empty<string>();

        while (await csv.ReadAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            if (rows.Count >= MaxRowCount)
                throw new InvalidOperationException(
                    $"CSV file exceeds the maximum of {MaxRowCount:N0} rows.");

            var record = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in headers)
            {
                var value = csv.GetField(header) ?? string.Empty;
                if (value.Length > MaxFieldLength)
                    value = value[..MaxFieldLength];
                record[header] = value;
            }

            rows.Add(record);
        }

        return rows;
    }
}
