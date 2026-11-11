using System.Text.Json;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.History;
using SmartTrack.ClientCore.Presentation;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

public sealed class CartonBarcodeTests
{
    private static readonly Guid Factory = Guid.NewGuid();
    private static readonly ProductResponse Motul = Product("113322");
    private static readonly ProductResponse Other = Product("112811");
    private static readonly IReadOnlyList<ProductResponse> Products = [Motul, Other, Product("P-100")];

    private static ProductResponse Product(string code) => new() { Id = Guid.NewGuid(), FactoryId = Factory, Code = code, Name = code };

    private static BatchResponse Batch(string code) => new() { Id = Guid.NewGuid(), FactoryId = Factory, Code = code };

    [Fact]
    public void Twenty_digits_split_six_seven_seven()
    {
        Assert.Equal(ScannedCodeKind.Carton, CartonBarcode.Classify("11332211139066892629", out var carton));
        Assert.Equal(new CartonCode("113322", "1113906", "6892629"), carton);
    }

    [Theory]
    [InlineData("3374650421858", ScannedCodeKind.Ean)]
    [InlineData("1113906689262", ScannedCodeKind.Ean)]
    [InlineData("1133221113906689262", ScannedCodeKind.WrongLength)]
    [InlineData("113322111390668926290", ScannedCodeKind.WrongLength)]
    [InlineData("113322", ScannedCodeKind.Other)]
    [InlineData("P-100", ScannedCodeKind.Other)]
    [InlineData("1133221113906689262A", ScannedCodeKind.Other)]
    public void Other_codes_are_classified(string code, ScannedCodeKind kind)
    {
        Assert.Equal(kind, CartonBarcode.Classify(code, out var carton));
        Assert.Null(carton);
    }

    [Fact]
    public void Carton_rules_apply_only_to_a_factory_with_sap_codes()
    {
        Assert.True(CartonBarcode.FactoryUsesSapCodes(Products));
        Assert.False(CartonBarcode.FactoryUsesSapCodes([Product("P-100"), Product("1133221")]));
    }

    private static CartonSelectionKind Decide(string code, ProductResponse? product, BatchResponse? batch,
        bool running = false, bool starting = false, bool locked = false)
    {
        CartonBarcode.Classify(code, out var carton);
        return CartonBarcode.Decide(carton!, Products, product, batch, running, starting, locked).Kind;
    }

    [Fact]
    public void Carton_decisions_follow_the_console_state()
    {
        const string carton = "11332211139066892629";
        var sameBatch = Batch("1113906");
        var otherBatch = Batch("1000001");
        Assert.Equal(CartonSelectionKind.UnknownSap, Decide("99999911139066892629", null, null));
        Assert.Equal(CartonSelectionKind.Select, Decide(carton, null, null));
        Assert.Equal(CartonSelectionKind.Select, Decide(carton, Motul, otherBatch));
        Assert.Equal(CartonSelectionKind.ConfirmSwitch, Decide(carton, Other, null));
        Assert.Equal(CartonSelectionKind.ConfirmUnlockAndSwitch, Decide(carton, Other, otherBatch, locked: true));
        Assert.Equal(CartonSelectionKind.ConfirmUnlockAndSwitch, Decide(carton, Motul, otherBatch, locked: true));
        Assert.Equal(CartonSelectionKind.AlreadySelected, Decide(carton, Motul, sameBatch, locked: true));
        Assert.Equal(CartonSelectionKind.AlreadySelected, Decide(carton, Motul, sameBatch, running: true, locked: true));
        // Never a change while production runs or starts.
        Assert.Equal(CartonSelectionKind.Running, Decide(carton, Other, otherBatch, running: true, locked: true));
        Assert.Equal(CartonSelectionKind.Running, Decide(carton, Motul, otherBatch, starting: true));
    }

    [Fact]
    public void History_shows_the_sap_snapshot_after_the_operator()
    {
        var index = HistoryPresentation.CoreHeaders.ToList().IndexOf("SAP");
        Assert.Equal(HistoryPresentation.CoreHeaders.ToList().IndexOf("Operator") + 1, index);
        Assert.Equal(["SAP", "DN", "Customer", "Carton extra"], HistoryPresentation.CoreHeaders.Skip(index).Take(4));
        Assert.Equal(HistoryPresentation.CoreHeaders.Count, HistoryColumnLayout.CoreDesignWidths.Count);
        Assert.True(ExportTemplateDraft.ValidSource("carton_extra"));
        Assert.DoesNotContain("sap_code", ExportTemplateDraft.CoreSources);
    }

    [Fact]
    public void Import_and_export_codes_have_plain_texts()
    {
        Assert.Equal("last file refused: one SAP code has two different DN numbers or customers",
            SapPresentation.ErrorText("rejected:conflicting_sap_code"));
        Assert.Equal("the outgoing or staging folder is not available", SapPresentation.ErrorText("folder_unavailable"));
        Assert.Equal("none", SapPresentation.ErrorText(null));
    }

    [Fact]
    public void Audit_details_of_the_new_actions()
    {
        AuditEntry Entry(string action, string json) => new(Guid.NewGuid(), DateTimeOffset.UnixEpoch, action, "superuser", null, null,
            null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!);
        Assert.Equal("Picklist_1.csv · 12 rows",
            AuditPresentation.Details(Entry("sap_mappings_imported", """{"file":"Picklist_1.csv","rows":12}""")));
        Assert.Equal("bad.csv · a SAP code is not 6 digits (line 3)",
            AuditPresentation.Details(Entry("sap_mappings_rejected", """{"file":"bad.csv","error":"bad_sap_code","line":3}""")));
        Assert.Equal("40 scans deleted · 2 batches · backup B",
            AuditPresentation.Details(Entry("production_data_cleared",
                """{"event_receipts":40,"batches":2,"include_batches":true,"include_sap_mappings":false,"backup":"B"}""")));
        Assert.Contains("production_data_cleared", AuditPresentation.FilterActions);
    }
}
