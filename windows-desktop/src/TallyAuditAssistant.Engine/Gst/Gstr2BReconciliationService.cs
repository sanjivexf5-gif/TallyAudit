using System.Globalization;
using System.Text;
using Dapper;
using TallyAuditAssistant.Data;

namespace TallyAuditAssistant.Engine.Gst;

public enum Gstr2BMatchStatus { Matched, ValueMismatch, GstinMismatch, InvalidBooksGstin, BooksOnly, Gstr2BOnly }

public sealed record Gstr2BInvoice(string SupplierGstin, string InvoiceNumber, DateTime? InvoiceDate,
    decimal InvoiceValue, decimal TaxableValue, decimal Igst, decimal Cgst, decimal Sgst, decimal Cess);

public sealed record Gstr2BReconciliationItem(Gstr2BMatchStatus Status, string InvoiceNumber,
    string? SupplierGstin, string? TallyVoucherNumber, DateTime? InvoiceDate,
    decimal? BooksValue, decimal? PortalValue, decimal Difference, string Explanation);

public sealed class Gstr2BReconciliationReport
{
    public string CompanyId { get; init; } = "";
    public DateTime FromDate { get; init; }
    public DateTime ToDate { get; init; }
    public int ImportedRows { get; init; }
    public IReadOnlyList<Gstr2BReconciliationItem> Items { get; init; } = Array.Empty<Gstr2BReconciliationItem>();
    public int MatchedCount => Items.Count(x => x.Status == Gstr2BMatchStatus.Matched);
    public int ExceptionCount => Items.Count(x => x.Status != Gstr2BMatchStatus.Matched);
}

/// <summary>CSV-based GSTR-2B B2B invoice screening against Tally purchase vouchers. Not an ITC eligibility determination.</summary>
public sealed class Gstr2BReconciliationService
{
    private readonly SqliteConnectionFactory _factory;
    public Gstr2BReconciliationService(SqliteConnectionFactory factory) => _factory = factory;

    public async Task<Gstr2BReconciliationReport> ReconcileCsvAsync(string companyId, DateTime fromDate,
        DateTime toDate, string csvPath, decimal tolerance = 1m, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(companyId)) throw new ArgumentException("Company is required.", nameof(companyId));
        if (fromDate.Date > toDate.Date) throw new ArgumentException("From date must not exceed To date.");
        if (tolerance < 0) throw new ArgumentOutOfRangeException(nameof(tolerance));
        if (!File.Exists(csvPath)) throw new FileNotFoundException("GSTR-2B CSV file not found.", csvPath);

        var portal = ParseCsv(await File.ReadAllTextAsync(csvPath, Encoding.UTF8, cancellationToken));
        portal = portal.Where(x => x.InvoiceDate == null ||
            (x.InvoiceDate.Value.Date >= fromDate.Date && x.InvoiceDate.Value.Date <= toDate.Date)).ToList();

        using var db = await _factory.CreateConnectionAsync(cancellationToken);
        const string sql = @"
            SELECT COALESCE(NULLIF(TRIM(v.ReferenceNumber),''), NULLIF(TRIM(v.VoucherNumber),'')) AS InvoiceNumber,
                   v.VoucherNumber, v.VoucherDate, v.TotalAmount AS InvoiceValue, l.GSTIN AS SupplierGstin
            FROM Vouchers v
            LEFT JOIN Ledgers l ON l.CompanyId=v.CompanyId AND l.Name=v.PartyLedgerName
            WHERE v.CompanyId=@CompanyId AND v.VoucherTypeName LIKE '%Purchase%'
              AND COALESCE(v.IsCancelled,0)=0
              AND DATE(v.VoucherDate) BETWEEN DATE(@FromDate) AND DATE(@ToDate)
            ORDER BY v.VoucherDate, v.VoucherNumber;";
        var rows = await db.QueryAsync(new CommandDefinition(sql, new {
            CompanyId=companyId, FromDate=fromDate.ToString("yyyy-MM-dd"), ToDate=toDate.ToString("yyyy-MM-dd")
        }, cancellationToken:cancellationToken));
        var books = rows.Select(x =>
        {
            var gstin = NormalizeGstin(x.SupplierGstin?.ToString());
            return new Book(NormalizeInvoice(x.InvoiceNumber?.ToString()), gstin,
                x.VoucherNumber?.ToString(), ParseDate(x.VoucherDate?.ToString()),
                Convert.ToDecimal(x.InvoiceValue, CultureInfo.InvariantCulture), GstinValidator.IsValid(gstin));
        }).Where(x => x.Invoice.Length > 0).ToList();

        var remainingBooks = new HashSet<int>(Enumerable.Range(0,books.Count));
        var remainingPortal = new HashSet<int>(Enumerable.Range(0,portal.Count));
        var portalByInvoice = remainingPortal.GroupBy(i=>NormalizeInvoice(portal[i].InvoiceNumber))
            .ToDictionary(g=>g.Key,g=>g.ToList(),StringComparer.OrdinalIgnoreCase);
        var output = new List<Gstr2BReconciliationItem>();

        foreach (var bi in remainingBooks.ToArray())
        {
            var book=books[bi];
            // An invalid or missing Tally supplier GSTIN cannot establish a safe invoice match.
            if (!book.IsGstinValid) continue;
            if (!portalByInvoice.TryGetValue(book.Invoice,out var candidates)) continue;
            var available = candidates.Where(remainingPortal.Contains).ToArray();
            if (available.Length == 0) continue;
            var exactGstin = available.FirstOrDefault(i =>
                NormalizeGstin(portal[i].SupplierGstin).Equals(book.Gstin, StringComparison.OrdinalIgnoreCase), -1);
            // If the same invoice number exists for multiple suppliers and none has
            // the Tally GSTIN, do not guess which portal row belongs to this voucher.
            var pi = exactGstin >= 0 ? exactGstin : available.Length == 1 ? available[0] : -1;
            if (pi < 0) continue;
            var p=portal[pi]; remainingBooks.Remove(bi); remainingPortal.Remove(pi);
            var bg=book.Gstin; var pg=NormalizeGstin(p.SupplierGstin); var diff=Math.Abs(book.Value-p.InvoiceValue);
            if (bg.Length>0 && pg.Length>0 && !bg.Equals(pg,StringComparison.OrdinalIgnoreCase))
                output.Add(new(Gstr2BMatchStatus.GstinMismatch,p.InvoiceNumber,p.SupplierGstin,book.Voucher,
                    p.InvoiceDate,book.Value,p.InvoiceValue,diff,"Invoice number matches but supplier GSTIN differs. Verify supplier identity and source invoice."));
            else
                output.Add(new(diff>tolerance?Gstr2BMatchStatus.ValueMismatch:Gstr2BMatchStatus.Matched,
                    p.InvoiceNumber,p.SupplierGstin,book.Voucher,p.InvoiceDate,book.Value,p.InvoiceValue,diff,
                    diff>tolerance?"Invoice value differs. Compare taxable value, tax components, rounding and amendments."
                    :"Invoice number, supplier GSTIN and invoice value agree within tolerance."));
        }
        foreach(var i in remainingBooks)
        {
            var b = books[i];
            if (!b.IsGstinValid)
                output.Add(new(Gstr2BMatchStatus.InvalidBooksGstin, b.Invoice, b.Gstin, b.Voucher, b.Date,
                    b.Value, null, b.Value,
                    "Purchase voucher has a missing or invalid supplier GSTIN in Tally. No GSTR-2B match is asserted; correct the supplier master and rerun."));
            else
                output.Add(new(Gstr2BMatchStatus.BooksOnly,b.Invoice,b.Gstin,b.Voucher,b.Date,b.Value,null,b.Value,
                    "Purchase voucher exists in Tally but no matching invoice number was found in imported GSTR-2B rows."));
        }
        foreach(var i in remainingPortal){var p=portal[i];output.Add(new(Gstr2BMatchStatus.Gstr2BOnly,p.InvoiceNumber,p.SupplierGstin,null,p.InvoiceDate,null,p.InvoiceValue,p.InvoiceValue,
            "Invoice appears in GSTR-2B but no matching purchase voucher was found in this company and period."));}

        return new(){CompanyId=companyId,FromDate=fromDate.Date,ToDate=toDate.Date,ImportedRows=portal.Count,
            Items=output.OrderBy(x=>x.Status).ThenBy(x=>x.InvoiceDate).ThenBy(x=>x.InvoiceNumber).ToArray()};
    }

    public static IReadOnlyList<Gstr2BInvoice> ParseCsv(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
            throw new InvalidDataException("CSV file is empty.");
        var rows = ReadRows(csv);
        if (rows.Count < 2)
            throw new InvalidDataException("CSV must contain a header and at least one invoice row.");

        var headerNames = rows[0].Select(Header).ToArray();
        if (headerNames.Any(x => x.Length == 0))
            throw new InvalidDataException("GSTR-2B CSV contains a blank column header.");
        var duplicateHeaders = headerNames.GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        if (duplicateHeaders.Length > 0)
            throw new InvalidDataException($"GSTR-2B CSV contains duplicate headers: {string.Join(", ", duplicateHeaders)}.");
        var headers = headerNames.Select((key, index) => (key, index))
            .ToDictionary(x => x.key, x => x.index, StringComparer.OrdinalIgnoreCase);
        int Col(params string[] names)
        {
            foreach (var name in names)
                if (headers.TryGetValue(Header(name), out var index)) return index;
            return -1;
        }

        var gst = Col("GSTIN of supplier", "Supplier GSTIN", "GSTIN/UIN of Supplier", "GSTIN");
        var inv = Col("Invoice number", "Invoice No", "Document Number", "Note Number");
        var date = Col("Invoice Date", "Document Date", "Note Date");
        var value = Col("Invoice Value", "Document Value", "Note Value");
        var taxable = Col("Taxable Value", "Taxable Amount");
        var igst = Col("Integrated Tax", "IGST");
        var cgst = Col("Central Tax", "CGST");
        var sgst = Col("State/UT Tax", "State Tax", "SGST");
        var cess = Col("Cess");
        if (gst < 0 || inv < 0 || value < 0)
            throw new InvalidDataException("Required columns missing: supplier GSTIN, invoice number and invoice value.");

        string Cell(List<string> row, int index) =>
            index >= 0 && index < row.Count ? row[index].Trim() : string.Empty;

        var result = new List<Gstr2BInvoice>();
        for (var n = 1; n < rows.Count; n++)
        {
            var row = rows[n];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            if (row.Count != rows[0].Count)
                throw new InvalidDataException($"GSTR-2B CSV row {n + 1} has {row.Count} fields; expected {rows[0].Count}.");

            var supplierGstin = NormalizeGstin(Cell(row, gst));
            var invoiceNumber = Cell(row, inv);
            if (supplierGstin.Length == 0 && invoiceNumber.Length == 0) continue;
            if (!GstinValidator.IsValid(supplierGstin))
                throw new InvalidDataException($"Invalid supplier GSTIN format or checksum on CSV row {n + 1}.");
            if (invoiceNumber.Length == 0)
                throw new InvalidDataException($"Missing invoice number on CSV row {n + 1}.");
            DateTime? invoiceDate = date < 0 ? null : ParseRequiredDate(Cell(row, date), n + 1);
            result.Add(new(supplierGstin, invoiceNumber, invoiceDate,
                Amount(Cell(row, value), n + 1, "invoice value"),
                Amount(Cell(row, taxable), n + 1, "taxable value"),
                Amount(Cell(row, igst), n + 1, "IGST"),
                Amount(Cell(row, cgst), n + 1, "CGST"),
                Amount(Cell(row, sgst), n + 1, "SGST"),
                Amount(Cell(row, cess), n + 1, "cess")));
        }
        if (result.Count == 0)
            throw new InvalidDataException("No valid B2B invoice rows found.");
        return result;
    }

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
                else if (c == '"')
                { inQuotes = false; quoteClosed = true; }
                else field.Append(c);
                continue;
            }
            if (c == '"')
            {
                if (field.Length != 0 || quoteClosed)
                    throw new InvalidDataException("GSTR-2B CSV contains a quote inside an unquoted field.");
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
                row = new List<string>();
            }
            else
            {
                if (quoteClosed && !char.IsWhiteSpace(c))
                    throw new InvalidDataException("GSTR-2B CSV contains trailing characters after a quoted field.");
                if (!quoteClosed) field.Append(c);
            }
        }
        if (inQuotes)
            throw new InvalidDataException("GSTR-2B CSV has an unterminated quoted field.");
        row.Add(field.ToString());
        if (row.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add(row);
        return rows;
    }

    private static string Header(string s)=>new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    private static string NormalizeGstin(string? s)=>(s??"").Trim().Replace(" ","").ToUpperInvariant();
    private static string NormalizeInvoice(string? s)=>new((s??"").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
    private static DateTime? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTime.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date)
            ? date : null;
    }

    private static DateTime ParseRequiredDate(string? value, int row)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"Missing invoice date on GSTR-2B CSV row {row}.");
        string[] formats = ["dd-MM-yyyy", "dd/MM/yyyy", "yyyy-MM-dd", "d-M-yyyy", "d/M/yyyy"];
        if (DateTime.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date.Date;
        throw new InvalidDataException($"Invalid invoice date on GSTR-2B CSV row {row}.");
    }
    private static decimal Amount(string value, int row, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim() == "-") return 0m;
        var normalized = value.Replace(",", "", StringComparison.Ordinal).Replace("₹", "", StringComparison.Ordinal).Trim();
        if (!decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
            throw new InvalidDataException($"Invalid {field} on CSV row {row}.");
        if (amount < 0)
            throw new InvalidDataException($"Negative {field} is not allowed on GSTR-2B CSV row {row}.");
        return amount;
    }
    private sealed record Book(string Invoice,string Gstin,string? Voucher,DateTime? Date,decimal Value,bool IsGstinValid);
}
