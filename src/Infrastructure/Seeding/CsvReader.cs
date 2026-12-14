using System.Text;

namespace PricePred.Infrastructure.Seeding;

/// <summary>Minimal header-based CSV reader (RFC 4180 quoting, no embedded newlines) for the pipeline's output files.</summary>
internal static class CsvReader
{
    public static IEnumerable<IReadOnlyDictionary<string, string>> Read(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8);
        var headerLine = reader.ReadLine() ?? throw new InvalidDataException($"'{path}' is empty.");
        var header = SplitLine(headerLine);

        string? line;
        var lineNumber = 1;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            var fields = SplitLine(line);
            if (fields.Count != header.Count)
                throw new InvalidDataException($"{path}:{lineNumber} has {fields.Count} fields, expected {header.Count}.");

            var row = new Dictionary<string, string>(header.Count);
            for (var i = 0; i < header.Count; i++) row[header[i]] = fields[i];
            yield return row;
        }
    }

    internal static List<string> SplitLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else current.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { fields.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        fields.Add(current.ToString());
        return fields;
    }
}
