using TallyAuditAssistant.Engine.Gst;
using Xunit;

namespace TallyAuditAssistant.Tests;

public sealed class Gstr3BWorkpaperCsvParserTests
{
    [Fact]
    public void ParseLiabilities_MapsCanonicalColumnsAndQuotedIdentifiers()
    {
        const string csv = "Source ID,Document Date,Section,Taxable Value,IGST,CGST,SGST,Cess\r\n" +
            "V-1,2026-04-05,Outward Taxable,1,00,000,0,900,900,0";
        // Amounts containing thousands separators must be quoted in CSV.
        const string quoted = "Source ID,Document Date,Section,Taxable Value,IGST,CGST,SGST,Cess\r\n" +
            "V-1,2026-04-05,Outward Taxable,\"100,000.00\",0,900,900,0";
        var row = Assert.Single(Gstr3BWorkpaperCsvParser.ParseLiabilities(quoted));
        Assert.Equal("V-1", row.SourceId);
        Assert.Equal(new DateTime(2026, 4, 5), row.DocumentDate);
        Assert.Equal(Gstr3BLiabilitySection.OutwardTaxable, row.Section);
        Assert.Equal(100000m, row.TaxableValue);
        Assert.Equal(900m, row.Cgst);
    }

    [Fact]
    public void ParseItcAndReversals_MapsTheirIndependentClassifications()
    {
        const string itc = "Source ID,Document Date,Category,IGST,CGST,SGST,Cess\nI-1,05/04/2026,Import Goods,100,200,200,0";
        const string reversal = "Source ID,Document Date,Category,IGST,CGST,SGST,Cess\nR-1,05-04-2026,Other Reversal,0,25,25,0";
        Assert.Equal(Gstr3BItcCategory.ImportGoods, Assert.Single(Gstr3BWorkpaperCsvParser.ParseItcLines(itc)).Category);
        Assert.Equal(Gstr3BReversalCategory.OtherReversal, Assert.Single(Gstr3BWorkpaperCsvParser.ParseReversals(reversal)).Category);
    }

    [Theory]
    [InlineData("Source ID,Source ID,Document Date,Section,Taxable Value,IGST,CGST,SGST,Cess\nV-1,V-2,2026-04-05,OutwardTaxable,100,0,9,9,0")]
    [InlineData("Source ID,Document Date,Section,Taxable Value,IGST,CGST,SGST,Cess\nV-1,2026-04-05,Unknown,100,0,9,9,0")]
    [InlineData("Source ID,Document Date,Section,Taxable Value,IGST,CGST,SGST,Cess\nV-1,not-a-date,OutwardTaxable,100,0,9,9,0")]
    [InlineData("Source ID,Document Date,Section,Taxable Value,IGST,CGST,SGST,Cess\nV-1,2026-04-05,OutwardTaxable,abc,0,9,9,0")]
    [InlineData("Source ID,Document Date,Section,Taxable Value,IGST,CGST,SGST,Cess\nV-1,2026-04-05,OutwardTaxable,100,0,9,9,0,EXTRA")]
    public void ParseLiabilities_RejectsAmbiguousOrMalformedRows(string csv)
    {
        Assert.Throws<InvalidDataException>(() => Gstr3BWorkpaperCsvParser.ParseLiabilities(csv));
    }

    [Fact]
    public void ParseLiabilities_RejectsMissingRequiredColumns()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            Gstr3BWorkpaperCsvParser.ParseLiabilities("Source ID,Document Date,Section\nV-1,2026-04-05,OutwardTaxable"));
        Assert.Contains("Required GSTR-3B", error.Message);
    }

    [Fact]
    public void ParseLiabilities_RejectsUnterminatedQuotedFields()
    {
        const string csv = "Source ID,Document Date,Section,Taxable Value,IGST,CGST,SGST,Cess\nV-1,2026-04-05,OutwardTaxable,\"100,0,9,9,0";
        Assert.Throws<InvalidDataException>(() => Gstr3BWorkpaperCsvParser.ParseLiabilities(csv));
    }
}
