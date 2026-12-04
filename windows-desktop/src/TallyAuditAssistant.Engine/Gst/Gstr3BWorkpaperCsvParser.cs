using System.Globalization;
using System.Text;

namespace TallyAuditAssistant.Engine.Gst;

/// <summary>
/// Parses normalized, review-ready GSTR-3B source CSVs. Separate files are used for
/// liabilities, available ITC and reversals so a column cannot be silently reinterpreted.
/// </summary>
public static class Gstr3BWorkpaperCsvParser
{
    public static IReadOnlyList<Gstr3BLiabilityLine> ParseLiabilities(string csv) =>
        Parse(csv, "Section", new[] { "Source ID", "Document Date", "Section", "Taxable Value", "IGST", "CGST", "SGST", "Cess" },
            (row, get, line) => new Gstr3BLiabilityLine(
                get(row, "Source ID"), Date(get(row, "Document Date"), line),
                EnumValue<Gstr3BLiabilitySection>(get(row, "Section"), "liability section", line),
                Amount(get(row, "Taxable Value"), "taxable value", line),
                Amount(get(row, "IGST"), "IGST", line), Amount(get(row, "CGST"), "CGST", line),
                Amount(get(row, "SGST"), "SGST", line), Amount(get(row, "Cess"), "cess", line)));

    public static IReadOnlyList<Gstr3BItcLine> ParseItcLines(string csv) =>
        Parse(csv, "Category", new[] { "Source ID", "Document Date", "Category", "IGST", "CGST", "SGST", "Cess" },
            (row, get, line) => new Gstr3BItcLine(
                get(row, "Source ID"), Date(get(row, "Document Date"), line),
                EnumValue<Gstr3BItcCategory>(get(row, "Category"), "ITC category", line),
                Amount(get(row, "IGST"), "IGST", line), Amount(get(row, "CGST"), "CGST", line),
                Amount(get(row, "SGST"), "SGST", line), Amount(get(row, "Cess"), "cess", line)));

    public static IReadOnlyList<Gstr3BItcReversal> ParseReversals(string csv) =>
        Parse(csv, "Category", new[] { "Source ID", "Document Date", "Category", "IGST", "CGST", "SGST", "Cess" },
            (row, get, line) => new Gstr3BItcReversal(
                get(row, "Source ID"), Date(get(row, "Document Date"), line),
                EnumValue<Gstr3BReversalCategory>(get(row, "Category"), "reversal category", line),
                Amount(get(row, "IGST"), "IGST", line), Amount(get(row, "CGST"), "CGST", line),
                Amount(get(row, "SGST"), "SGST", line), Amount(get(row, "Cess"), "cess", line)));

    private static IReadOnlyList<T> Parse<T>(string csv, string categoryHeader, string[] required,
        Func<IReadOnlyList<string>, Func<IReadOnlyList<string>, string, string>, int, T> map)
    {
        if (string.IsNullOrWhiteSpace(csv)) throw new InvalidDataException("GSTR-3B CSV is empty.");
        var rows = ReadRows(csv);
        if (rows.Count < 2) throw new InvalidDataException("GSTR-3B CSV must contain a header and at least one source row.");

        var headerPairs = rows[0].Select((value, index) => (Name: Normalize(value), Index: index)).ToArray();
        if (headerPairs.Any(x => x.Name.Length == 0))
            throw new InvalidDataException("GSTR-3B CSV contains a blank column header.");
        var duplicates = headerPairs.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        if (duplicates.Length > 0)
            throw new InvalidDataException($"GSTR-3B CSV contains duplicate headers: {string.Join(", ", duplicates)}.");
        var headers = headerPairs.ToDictionary(x => x.Name, x => x.Index, StringComparer.OrdinalIgnoreCase);
        var missing = required.Where(x => !headers.ContainsKey(Normalize(x))).ToArray();
        if (missing.Length > 0)
            throw new InvalidDataException($"Required GSTR-3B {categoryHeader} CSV columns missing: {string.Join(", ", missing)}.");
        var unexpected = headers.Keys.Where(x => !required.Select(Normalize).Contains(x, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (unexpected.Length > 0)
            throw new InvalidDataException($"GSTR-3B CSV contains unsupported columns: {string.Join(", ", unexpected)}.");

        string Get(IReadOnlyList<string> row, string name)
        {
            var index = headers[Normalize(name)];
            return index < row.Count ? row[index].Trim() : string.Empty;
        }

        var result = new List<T>();
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            if (row.Count > rows[0].Count)
                throw new InvalidDataException($"GSTR-3B CSV row {i + 1} contains more fields than the header.");
            if (row.Count < rows[0].Count && row.Skip(required.Length).Any(x => !string.IsNullOrWhiteSpace(x)))
                throw new InvalidDataException($"GSTR-3B CSV row {i + 1} has an incomplete column layout.");
            result.Add(map(row, Get, i + 1));
        }
        if (result.Count == 0) throw new InvalidDataException("No GSTR-3B source rows found.");
        return result;
    }

    private static DateTime Date(string value, int line)
    {
        string[] formats = ["yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "d-M-yyyy", "d/M/yyyy"];
        if (!DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new InvalidDataException($"Invalid document date on GSTR-3B CSV row {line}.");
        return date.Date;
    }

    private static decimal Amount(string value, string field, int line)
    {
        var normalized = value.Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace("₹", string.Empty, StringComparison.Ordinal).Trim();
        if (!decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
            throw new InvalidDataException($"Invalid {field} amount on GSTR-3B CSV row {line}.");
        return amount;
    }

    private static T EnumValue<T>(string value, string field, int line) where T : struct, Enum
    {
        var normalized = Normalize(value);
        var match = Enum.GetNames<T>().FirstOrDefault(name => Normalize(name) == normalized);
        if (match is null || !Enum.TryParse<T>(match, out var parsed))
            throw new InvalidDataException($"Unknown {field} on GSTR-3B CSV row {line}.");
        return parsed;
    }

    private static string Normalize(string value) =>
        new((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static List<List<string>> ReadRows(string csv)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var quoteClosed = false;
        csv = csv.TrimStart('\uFEFF');

        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < csv.Length && csv[i + 1] == '"')
                { field.Append('"'); i++; }
                else if (c == '"') { inQuotes = false; quoteClosed = true; }
                else field.Append(c);
                continue;
            }
            if (c == '"')
            {
                if (field.Length != 0 || quoteClosed)
                    throw new InvalidDataException("GSTR-3B CSV contains a quote inside an unquoted field.");
                inQuotes = true;
            }
            else if (c == ',')
            {
                row.Add(field.ToString()); field.Clear(); quoteClosed = false;
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear(); quoteClosed = false;
                if (row.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add(row);
                row = [];
            }
            else
            {
                if (quoteClosed && !char.IsWhiteSpace(c))
                    throw new InvalidDataException("GSTR-3B CSV contains trailing characters after a quoted field.");
                if (!quoteClosed) field.Append(c);
            }
        }
        if (inQuotes) throw new InvalidDataException("GSTR-3B CSV has an unterminated quoted field.");
        row.Add(field.ToString());
        if (row.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add(row);
        return rows;
    }
}
