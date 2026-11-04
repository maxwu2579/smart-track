using System.Text.Json;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Tests;

public class AuditPresentationTests
{
    private static AuditEntry Entry(string action, object details, string? actor = null, string? target = null) =>
        new(Guid.NewGuid(), DateTimeOffset.UtcNow, action, actor, "user", Guid.NewGuid(), target,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(details))!);

    [Fact]
    public void Actions_and_names_are_presented()
    {
        Assert.Equal("Logged in", AuditPresentation.ActionText("login"));
        Assert.Equal("Login refused (account locked)", AuditPresentation.ActionText("login_locked"));
        Assert.Equal("Production stopped", AuditPresentation.ActionText("production_stopped"));
        Assert.Equal("unrecognized", AuditPresentation.ActionText("unrecognized"));
        var entry = Entry("login", new { }, target: "target");
        Assert.Equal("—", AuditPresentation.UserText(entry));
        Assert.Equal("target", AuditPresentation.TargetText(entry));
    }

    [Fact]
    public void Known_details_are_formatted()
    {
        Assert.Equal("Product P-LIVE · Batch B-1 · Session 3", AuditPresentation.Details(
            Entry("production_started", new { product_code = "P-LIVE", batch_code = "B-1", session = 3 })));
        Assert.Equal("Camera: Host, Port", AuditPresentation.Details(
            Entry("settings_changed", new { area = "camera", fields = "Host,Port" })));
        Assert.Equal("Record the logged-in operator with scans: off", AuditPresentation.Details(
            Entry("setting_changed", new { setting = "record_operator", enabled = false })));
        Assert.Equal("Changed: display_name, active", AuditPresentation.Details(
            Entry("user_updated", new { fields = new[] { "display_name", "active" } })));
    }

    [Fact]
    public void Wrong_detail_types_are_ignored()
    {
        Assert.Equal("", AuditPresentation.Details(Entry("production_started", new { product_code = 1, batch_code = false, session = "3" })));
        Assert.Equal("", AuditPresentation.Details(Entry("setting_changed", new { setting = "record_operator", enabled = "true" })));
        Assert.Equal("", AuditPresentation.Details(Entry("user_updated", new { fields = false })));
        Assert.Equal("PLC", AuditPresentation.Details(Entry("settings_changed", new { area = "plc", fields = 4 })));
    }

    [Fact]
    public void Camera_fields_include_only_changed_names()
    {
        var previous = new CameraConnectionSettings("Fake", "", null);
        var current = new CameraConnectionSettings("SickTcp", "10.0.0.1", 2112);
        Assert.Equal(new[] { "Mode", "Host", "Port" }, AuditPresentation.ChangedFields(previous, current));
        Assert.Empty(AuditPresentation.ChangedFields(current, current));
        Assert.Equal(new[] { "Mode" }, AuditPresentation.ChangedFields(null, previous));
    }

    [Fact]
    public void Plc_fields_include_only_changed_names()
    {
        var previous = new PlcFieldSettings("Fake", null, "");
        var current = previous with { LogicalStationNumber = 2, RejectDevice = "M10" };
        Assert.Equal(new[] { "LogicalStationNumber", "RejectDevice" }, AuditPresentation.ChangedFields(previous, current));
        Assert.Empty(AuditPresentation.ChangedFields(current, current));
        Assert.Equal(new[] { "Mode", "RejectSignalBehaviour", "RejectPulseMilliseconds" }, AuditPresentation.ChangedFields(null, previous));
    }
}
