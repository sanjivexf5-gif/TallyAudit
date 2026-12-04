using TallyAuditAssistant.Engine.Gst;
using Xunit;

namespace TallyAuditAssistant.Tests;

public class Gstr1WorkpaperServiceTests
{
    private readonly Gstr1WorkpaperService _service = new();
    private static readonly DateTime From = new(2026, 4, 1);
    private static readonly DateTime To = new(2026, 4, 30);

    [Fact]
    public void Prepare_GroupsOutwardSuppliesByCategoryPosAndRate_AndCalculatesTotals()
    {
        var rows = new[]
        {
            new Gstr1OutwardSupply("V1", "INV-1", new(2026,4,2), "27AAACB2222D1ZF", "27", Gstr1SupplyCategory.B2B, 18, 10000, 0, 900, 900, 0),
            new Gstr1OutwardSupply("V2", "INV-2", new(2026,4,3), "27AAACB2222D1ZF", "27", Gstr1SupplyCategory.B2B, 18, 5000, 0, 450, 450, 0),
            new Gstr1OutwardSupply("V3", "INV-3", new(2026,4,4), null, "29", Gstr1SupplyCategory.B2CS, 5, 2000, 100, 0, 0, 0)
        };
        var result = _service.Prepare(From, To, rows);
        Assert.Equal(3, result.IncludedRowCount);
        Assert.Empty(result.Issues);
        Assert.Equal(2, result.Summaries.Count);
        var b2b = Assert.Single(result.Summaries.Where(x => x.Category == Gstr1SupplyCategory.B2B));
        Assert.Equal(2, b2b.DocumentCount); Assert.Equal(15000m, b2b.TaxableValue);
        Assert.Equal(1350m, b2b.Cgst); Assert.Equal(1350m, b2b.Sgst);
        Assert.Equal(2800m, result.TotalTax);
        Assert.Equal(17000m, result.TaxableValue);
    }

    [Fact]
    public void Prepare_ExcludesInvalidRowsAndReportsEveryIssue()
    {
        var rows = new[]
        {
            new Gstr1OutwardSupply("V1", "DUP-1", new(2026,4,2), null, "27", Gstr1SupplyCategory.B2CS, 18, 1000, 180, 0, 0, 0),
            new Gstr1OutwardSupply("V2", "DUP-1", new(2026,4,2), null, "27", Gstr1SupplyCategory.B2CS, 18, 1000, 180, 0, 0, 0),
            new Gstr1OutwardSupply("V3", "BAD-TAX", new(2026,4,3), null, "27", Gstr1SupplyCategory.B2CS, 18, 1000, 0, 45, 45, 0),
            new Gstr1OutwardSupply("V4", "OUTSIDE", new(2026,5,1), null, "27", Gstr1SupplyCategory.B2CS, 18, 1000, 180, 0, 0, 0),
            new Gstr1OutwardSupply("V5", "NOTE-1", new(2026,4,5), null, "27", Gstr1SupplyCategory.B2CS, 18, 1000, 180, 0, 0, 0, true)
        };
        var result = _service.Prepare(From, To, rows);
        Assert.Equal(0, result.IncludedRowCount);
        Assert.Equal(5, result.Issues.Count);
        Assert.Equal(2, result.Issues.Count(x => x.Code == "DUPLICATE_DOCUMENT"));
        Assert.Contains(result.Issues, x => x.Code == "TAX_AMOUNT_MISMATCH");
        Assert.Contains(result.Issues, x => x.Code == "OUTSIDE_PERIOD");
        Assert.Contains(result.Issues, x => x.Code == "LEGACY_CREDIT_NOTE_REVIEW");
        Assert.False(result.IsReadyForReview);
    }

    [Fact]
    public void Prepare_ExcludesEveryRowWhenSourceVoucherIdIsReusedAcrossInvoicesAndNotes()
    {
        var rows = new[]
        {
            new Gstr1OutwardSupply(" DUP-VOUCHER ", "INV-1", new(2026,4,2), null, "27",
                Gstr1SupplyCategory.B2CS, 18, 1000, 180, 0, 0, 0),
            new Gstr1OutwardSupply("dup-voucher", "INV-2", new(2026,4,3), null, "27",
                Gstr1SupplyCategory.B2CS, 18, 2000, 360, 0, 0, 0),
            new Gstr1OutwardSupply("UNIQUE", "INV-3", new(2026,4,4), null, "27",
                Gstr1SupplyCategory.B2CS, 18, 500, 90, 0, 0, 0),
            new Gstr1OutwardSupply("VALID", "INV-4", new(2026,4,5), null, "27",
                Gstr1SupplyCategory.B2CS, 18, 700, 126, 0, 0, 0)
        };
        var notes = new[]
        {
            new Gstr1AdjustmentNote("unique", "CN-1", new(2026,4,10), Gstr1AdjustmentNoteType.CreditNote,
                "INV-3", new(2026,4,4), null, "27", Gstr1SupplyCategory.B2CS, 18, 100, 18, 0, 0, 0)
        };

        var result = _service.Prepare(From, To, rows, notes);

        Assert.Equal(1, result.IncludedRowCount);
        Assert.Equal(0, result.IncludedNoteCount);
        Assert.Equal(700m, result.TaxableValue);
        Assert.Equal(4, result.Issues.Count(x => x.Code == "DUPLICATE_SOURCE_VOUCHER_ID"));
        Assert.False(result.IsReadyForReview);
    }

    [Fact]
    public void Prepare_RejectsRecipientGstinWithInvalidChecksum()
    {
        var row = new Gstr1OutwardSupply("V1", "INV-1", new(2026,4,2), "27AAACB2222D1Z9", "27",
            Gstr1SupplyCategory.B2B, 18, 1000, 0, 90, 90, 0);

        var result = _service.Prepare(From, To, new[] { row });

        Assert.Empty(result.Summaries);
        Assert.Contains(result.Issues, x => x.Code == "INVALID_RECIPIENT_GSTIN" &&
            x.Message.Contains("checksum", StringComparison.OrdinalIgnoreCase));
        Assert.False(result.IsReadyForReview);
    }

    [Fact]
    public void Prepare_RequiresRecipientGstinForB2B()
    {
        var row = new Gstr1OutwardSupply("V1", "INV-1", new(2026,4,2), null, "27", Gstr1SupplyCategory.B2B, 18, 1000, 0, 90, 90, 0);
        var result = _service.Prepare(From, To, new[] { row });
        Assert.Empty(result.Summaries);
        Assert.Contains(result.Issues, x => x.Code == "INVALID_RECIPIENT_GSTIN");
    }

    [Fact]
    public void Prepare_ValidatesB2clInterStateAndPeriodSpecificInvoiceThreshold()
    {
        var validCurrent = new Gstr1OutwardSupply("V1", "B2CL-1", new(2026, 4, 2), null, "29",
            Gstr1SupplyCategory.B2CL, 18, 100000, 18000, 0, 0, 0, false, 118000, "27");
        var belowCurrent = validCurrent with { VoucherId = "V2", InvoiceNumber = "B2CL-2", InvoiceValue = 100000 };
        var sameState = validCurrent with { VoucherId = "V3", InvoiceNumber = "B2CL-3", SupplierStateCode = "29" };
        var missingValue = validCurrent with { VoucherId = "V4", InvoiceNumber = "B2CL-4", InvoiceValue = null };
        var result = _service.Prepare(From, To, new[] { validCurrent, belowCurrent, sameState, missingValue });

        Assert.Equal(1, result.IncludedRowCount);
        Assert.Contains(result.Issues, x => x.Code == "B2CL_BELOW_THRESHOLD");
        Assert.Contains(result.Issues, x => x.Code == "B2CL_NOT_INTERSTATE");
        Assert.Contains(result.Issues, x => x.Code == "B2CL_CLASSIFICATION_DATA_MISSING");
    }

    [Fact]
    public void Prepare_UsesEarlierB2clThresholdBeforeAugust2024()
    {
        var row = new Gstr1OutwardSupply("V1", "OLD-B2CL", new(2024, 7, 31), null, "29",
            Gstr1SupplyCategory.B2CL, 18, 200000, 36000, 0, 0, 0, false, 250000, "27");
        var result = _service.Prepare(new(2024, 7, 1), new(2024, 7, 31), new[] { row });
        Assert.Empty(result.Summaries);
        Assert.Contains(result.Issues, x => x.Code == "B2CL_BELOW_THRESHOLD" && x.Message.Contains("250,000"));
    }

    [Fact]
    public void Prepare_RejectsInvalidPeriod()
    {
        Assert.Throws<ArgumentException>(() => _service.Prepare(To, From, Array.Empty<Gstr1OutwardSupply>()));
    }

    [Fact]
    public void Prepare_NetsCreditAndDebitNotesSeparatelyAndKeepsOriginalInvoiceTrace()
    {
        var invoice = new Gstr1OutwardSupply("V1", "INV-1", new(2026,4,2), "27AAACB2222D1ZF", "27",
            Gstr1SupplyCategory.B2B, 18, 10000, 0, 900, 900, 0);
        var notes = new[]
        {
            new Gstr1AdjustmentNote("V2", "CN-1", new(2026,4,10), Gstr1AdjustmentNoteType.CreditNote,
                "INV-1", new(2026,4,2), "27AAACB2222D1ZF", "27", Gstr1SupplyCategory.B2B, 18, 1000, 0, 90, 90, 0),
            new Gstr1AdjustmentNote("V3", "DN-1", new(2026,4,12), Gstr1AdjustmentNoteType.DebitNote,
                "INV-1", new(2026,4,2), "27AAACB2222D1ZF", "27", Gstr1SupplyCategory.B2B, 18, 500, 0, 45, 45, 0)
        };
        var result = _service.Prepare(From, To, new[] { invoice }, notes);
        Assert.True(result.IsReadyForReview);
        Assert.Empty(result.Issues);
        Assert.Equal(9500m, result.TaxableValue);
        Assert.Equal(855m, result.TotalCgst);
        Assert.Equal(855m, result.TotalSgst);
        Assert.Equal(1710m, result.TotalTax);
        Assert.Equal(2, result.NoteSummaries.Sum(x => x.DocumentCount));
        Assert.Equal(2, result.AdjustmentNotes.Count);
        var retainedCreditNote = Assert.Single(result.AdjustmentNotes, x => x.NoteType == Gstr1AdjustmentNoteType.CreditNote);
        Assert.Equal("V2", retainedCreditNote.VoucherId);
        Assert.Equal("CN-1", retainedCreditNote.NoteNumber);
        Assert.Equal("INV-1", retainedCreditNote.OriginalInvoiceNumber);
        Assert.Equal(new DateTime(2026, 4, 2), retainedCreditNote.OriginalInvoiceDate);
        Assert.Contains(result.NoteSummaries, x => x.NoteType == Gstr1AdjustmentNoteType.CreditNote && x.SignedTaxableValue == -1000m);
        Assert.Contains(result.NoteSummaries, x => x.NoteType == Gstr1AdjustmentNoteType.DebitNote && x.SignedTaxableValue == 500m);
    }

    [Fact]
    public void Prepare_RejectsDuplicateNotesAndInvalidOriginalInvoiceDates()
    {
        var notes = new[]
        {
            new Gstr1AdjustmentNote("V1", "CN-INVALID", new(2026,4,10), Gstr1AdjustmentNoteType.CreditNote,
                "INV-1", new(2026,4,11), null, "27", Gstr1SupplyCategory.B2CS, 18, 1000, 180, 0, 0, 0),
            new Gstr1AdjustmentNote("V2", "CN-1", new(2026,4,10), Gstr1AdjustmentNoteType.CreditNote,
                "INV-1", new(2026,4,2), null, "27", Gstr1SupplyCategory.B2CS, 18, 1000, 180, 0, 0, 0),
            new Gstr1AdjustmentNote("V3", " cn-1 ", new(2026,4,10), Gstr1AdjustmentNoteType.CreditNote,
                "INV-1", new(2026,4,2), null, "27", Gstr1SupplyCategory.B2CS, 18, 1000, 180, 0, 0, 0)
        };
        var result = _service.Prepare(From, To, Array.Empty<Gstr1OutwardSupply>(), notes);
        Assert.Contains(result.Issues, x => x.Code == "INVALID_ORIGINAL_INVOICE_DATE");
        Assert.Contains(result.Issues, x => x.Code == "DUPLICATE_ADJUSTMENT_NOTE");
        Assert.False(result.IsReadyForReview);
    }

    [Fact]
    public void Prepare_ExcludesEveryDuplicateInvoiceRegardlessOfSourceOrder()
    {
        var first = new Gstr1OutwardSupply("V1", " DUP-INV ", new(2026, 4, 2), null, "27",
            Gstr1SupplyCategory.B2CS, 18, 1000, 180, 0, 0, 0);
        var second = first with { VoucherId = "V2", InvoiceNumber = "dup-inv", TaxableValue = 2000, Igst = 360 };
        var independent = first with { VoucherId = "V3", InvoiceNumber = "UNIQUE", TaxableValue = 500, Igst = 90 };

        var forward = _service.Prepare(From, To, new[] { first, second, independent });
        var reverse = _service.Prepare(From, To, new[] { second, first, independent });

        Assert.Equal(1, forward.IncludedRowCount);
        Assert.Equal(1, reverse.IncludedRowCount);
        Assert.Equal(500m, forward.TaxableValue);
        Assert.Equal(forward.TaxableValue, reverse.TaxableValue);
        Assert.Equal(2, forward.Issues.Count(x => x.Code == "DUPLICATE_DOCUMENT"));
        Assert.Equal(2, reverse.Issues.Count(x => x.Code == "DUPLICATE_DOCUMENT"));
        Assert.False(forward.IsReadyForReview);
        Assert.False(reverse.IsReadyForReview);
    }

    [Fact]
    public void Prepare_ExcludesEveryDuplicateAdjustmentNoteRegardlessOfSourceOrder()
    {
        var first = new Gstr1AdjustmentNote("V1", " CN-1 ", new(2026, 4, 10),
            Gstr1AdjustmentNoteType.CreditNote, "INV-1", new(2026, 4, 2), null, "27",
            Gstr1SupplyCategory.B2CS, 18, 100, 18, 0, 0, 0);
        var second = first with { VoucherId = "V2", NoteNumber = "cn-1", TaxableValue = 200, Igst = 36 };
        var independent = first with { VoucherId = "V3", NoteNumber = "CN-2", TaxableValue = 50, Igst = 9 };

        var forward = _service.Prepare(From, To, Array.Empty<Gstr1OutwardSupply>(),
            new[] { first, second, independent });
        var reverse = _service.Prepare(From, To, Array.Empty<Gstr1OutwardSupply>(),
            new[] { second, first, independent });

        Assert.Equal(1, forward.IncludedNoteCount);
        Assert.Equal(1, reverse.IncludedNoteCount);
        Assert.Equal(-50m, forward.TaxableValue);
        Assert.Equal(forward.TaxableValue, reverse.TaxableValue);
        Assert.Equal(2, forward.Issues.Count(x => x.Code == "DUPLICATE_ADJUSTMENT_NOTE"));
        Assert.Equal(2, reverse.Issues.Count(x => x.Code == "DUPLICATE_ADJUSTMENT_NOTE"));
        Assert.False(forward.IsReadyForReview);
        Assert.False(reverse.IsReadyForReview);
    }

}
