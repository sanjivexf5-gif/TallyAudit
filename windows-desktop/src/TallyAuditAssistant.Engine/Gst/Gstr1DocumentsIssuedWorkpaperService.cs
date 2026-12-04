using System.Globalization;
using System.Text.RegularExpressions;

namespace TallyAuditAssistant.Engine.Gst;

/// <summary>
/// Validates and totals the GSTR-1 Table 13 document-series workpaper.
/// It does not generate GSTN payloads or file returns.
/// </summary>
public sealed class Gstr1DocumentsIssuedWorkpaperService
{
    private static readonly Regex NumericSuffix = new("^(.*?)([0-9]+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public Gstr1DocumentsIssuedWorkpaper Prepare(
        DateTime returnPeriodStart,
        DateTime returnPeriodEnd,
        IEnumerable<Gstr1DocumentSeries> sourceSeries,
        Gstr1Table13Applicability? applicability = null)
    {
        if (returnPeriodStart.Date > returnPeriodEnd.Date)
            throw new ArgumentException("Return period start must not exceed return period end.");
        ArgumentNullException.ThrowIfNull(sourceSeries);

        var rows = sourceSeries.ToList();
        var issues = new List<Gstr1DocumentsIssuedIssue>();
        var accepted = new List<Gstr1DocumentSeries>();
        var conflictingRows = FindConflictingRanges(rows);

        foreach (var (row, index) in rows.Select((value, index) => (value, index)))
        {
            void Issue(string code, string message) =>
                issues.Add(new(row.DocumentType, row.SerialNumberFrom, row.SerialNumberTo, code, message));

            if (!Enum.IsDefined(row.DocumentType))
            { Issue("INVALID_DOCUMENT_TYPE", "Select one of the twelve GSTR-1 Table 13 document categories."); continue; }
            var from = row.SerialNumberFrom?.Trim() ?? string.Empty;
            var to = row.SerialNumberTo?.Trim() ?? string.Empty;
            if (from.Length == 0 || to.Length == 0)
            { Issue("MISSING_SERIAL_RANGE", "Both From and To serial numbers are required."); continue; }
            if (row.TotalDocuments <= 0)
            { Issue("INVALID_TOTAL_DOCUMENTS", "Total number of documents must be greater than zero."); continue; }
            if (row.CancelledDocuments < 0 || row.CancelledDocuments > row.TotalDocuments)
            { Issue("INVALID_CANCELLED_COUNT", "Cancelled documents must be between zero and total documents."); continue; }

            var fromSuffix = NumericSuffix.Match(from);
            var toSuffix = NumericSuffix.Match(to);
            if (fromSuffix.Success || toSuffix.Success)
            {
                if (!fromSuffix.Success || !toSuffix.Success ||
                    !string.Equals(fromSuffix.Groups[1].Value, toSuffix.Groups[1].Value, StringComparison.OrdinalIgnoreCase) ||
                    !long.TryParse(fromSuffix.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                    !long.TryParse(toSuffix.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                { Issue("INVALID_SERIAL_RANGE_FORMAT", "From and To serial numbers must use the same prefix and a valid numeric suffix."); continue; }
            }

            if (TryGetNumericRange(from, to, out var range))
            {
                if (range.End < range.Start)
                { Issue("REVERSED_SERIAL_RANGE", "To serial number must not precede From serial number."); continue; }
                var capacity = (decimal)range.End - range.Start + 1m;
                if (row.TotalDocuments > capacity)
                { Issue("TOTAL_EXCEEDS_SERIAL_RANGE", "Total documents cannot exceed the number of serials in the stated range."); continue; }
            }
            else if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase) && row.TotalDocuments > 1)
            { Issue("TOTAL_EXCEEDS_SERIAL_RANGE", "A single serial number cannot represent more than one document."); continue; }

            if (conflictingRows.TryGetValue(index, out var conflictCode))
            {
                var message = conflictCode == "DUPLICATE_DOCUMENT_SERIES"
                    ? "This document category and serial range is duplicated; every duplicate row is excluded."
                    : "This serial range overlaps another range in the same document category; every conflicting row is excluded.";
                Issue(conflictCode, message);
                continue;
            }

            accepted.Add(row with { SerialNumberFrom = from, SerialNumberTo = to,
                EvidenceReference = string.IsNullOrWhiteSpace(row.EvidenceReference) ? null : row.EvidenceReference.Trim() });
        }

        var isPostMay2025 = returnPeriodStart.Date >= new DateTime(2025, 5, 1);
        var required = isPostMay2025 && (applicability?.RequiresDocumentsIssued ?? false);
        if (required && accepted.Count == 0)
            issues.Add(new(null, null, null, "TABLE13_REQUIRED",
                "From the May 2025 return period, Table 13 details are compulsory when data is reported in GSTR-1 Tables 4, 5, 6, 7, 8, 9, 10, 14 or 15."));

        return new Gstr1DocumentsIssuedWorkpaper
        {
            ReturnPeriodStart = returnPeriodStart.Date,
            ReturnPeriodEnd = returnPeriodEnd.Date,
            SourceSeriesCount = rows.Count,
            IncludedSeriesCount = accepted.Count,
            TotalDocuments = accepted.Sum(x => x.TotalDocuments),
            CancelledDocuments = accepted.Sum(x => x.CancelledDocuments),
            NetIssuedDocuments = accepted.Sum(x => x.NetIssuedDocuments),
            Series = accepted.ToArray(),
            Issues = issues,
            IsTableRequired = required
        };
    }

    private static Dictionary<int, string> FindConflictingRanges(IReadOnlyList<Gstr1DocumentSeries> rows)
    {
        var conflicts = new Dictionary<int, string>();
        for (var i = 0; i < rows.Count; i++)
        {
            var first = rows[i];
            if (!Enum.IsDefined(first.DocumentType)) continue;
            var firstFrom = first.SerialNumberFrom?.Trim() ?? string.Empty;
            var firstTo = first.SerialNumberTo?.Trim() ?? string.Empty;
            if (firstFrom.Length == 0 || firstTo.Length == 0) continue;

            for (var j = i + 1; j < rows.Count; j++)
            {
                var second = rows[j];
                if (second.DocumentType != first.DocumentType) continue;
                var secondFrom = second.SerialNumberFrom?.Trim() ?? string.Empty;
                var secondTo = second.SerialNumberTo?.Trim() ?? string.Empty;
                if (secondFrom.Length == 0 || secondTo.Length == 0 ||
                    !RangesOverlap(firstFrom, firstTo, secondFrom, secondTo))
                    continue;

                var isDuplicate = string.Equals(firstFrom, secondFrom, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(firstTo, secondTo, StringComparison.OrdinalIgnoreCase);
                var code = isDuplicate ? "DUPLICATE_DOCUMENT_SERIES" : "OVERLAPPING_SERIAL_RANGE";
                MarkConflict(conflicts, i, code);
                MarkConflict(conflicts, j, code);
            }
        }

        return conflicts;
    }

    private static void MarkConflict(Dictionary<int, string> conflicts, int index, string code)
    {
        if (!conflicts.TryGetValue(index, out var existing) ||
            (existing == "DUPLICATE_DOCUMENT_SERIES" && code == "OVERLAPPING_SERIAL_RANGE"))
            conflicts[index] = code;
    }

    private static bool TryGetNumericRange(string from, string to, out (long Start, long End) range)
    {
        range = default;
        var first = NumericSuffix.Match(from);
        var last = NumericSuffix.Match(to);
        if (!first.Success || !last.Success ||
            !string.Equals(first.Groups[1].Value, last.Groups[1].Value, StringComparison.OrdinalIgnoreCase) ||
            !long.TryParse(first.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
            !long.TryParse(last.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var end))
            return false;
        range = (start, end);
        return true;
    }

    private static bool RangesOverlap(string firstFrom, string firstTo, string secondFrom, string secondTo)
    {
        if (!TryGetNumericRange(firstFrom, firstTo, out var first) ||
            !TryGetNumericRange(secondFrom, secondTo, out var second))
            return string.Equals(firstFrom, secondFrom, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(firstTo, secondTo, StringComparison.OrdinalIgnoreCase);
        var firstPrefix = NumericSuffix.Match(firstFrom).Groups[1].Value;
        var secondPrefix = NumericSuffix.Match(secondFrom).Groups[1].Value;
        return string.Equals(firstPrefix, secondPrefix, StringComparison.OrdinalIgnoreCase) &&
               first.Start <= second.End && second.Start <= first.End;
    }
}
