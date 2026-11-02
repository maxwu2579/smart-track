using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// PLC field settings saved from System &amp; PLC (same-machine release): saved per installation (client state folder),
/// applied at the next start only, never an approval, and every existing write gate unchanged. No device is used:
/// MX Component is never created (a fake COM registry answers "not registered").
/// </summary>
public sealed class PlcFieldSettingsTests
{
    private static readonly PlcFieldSettings Station1M420 = new(PlcOptions.MxComponentMode, 1, "M420");

    private static ServiceProvider Start(string stateDirectory, Dictionary<string, string?>? extra = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["SmartTrack:Environment"] = "Production", ["SmartTrack:ApiBaseUrl"] = "http://127.0.0.1:1",
            ["SmartTrack:StateDirectory"] = stateDirectory,
        };
        foreach (var (key, value) in extra ?? [])
        {
            values[key] = value;
        }

        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IComRegistrationSource>(new FakeComRegistry { Is64BitProcess = true });
        return services.AddSmartTrackClientCore(new ConfigurationBuilder().AddInMemoryCollection(values).Build()).BuildServiceProvider();
    }

    private static PlcOptions Effective(ServiceProvider provider) => provider.GetRequiredService<IOptions<PlcOptions>>().Value;

    [Fact]
    public void Saved_settings_apply_at_the_next_start_only_and_stay_with_their_installation()
    {
        var installation = FakeStation.NewStateDirectory();
        var other = FakeStation.NewStateDirectory();
        using (var first = Start(installation))
        {
            Assert.Equal(PlcOptions.FakeMode, Effective(first).Mode);
            var field = first.GetRequiredService<PlcFieldConfiguration>();
            Assert.Null(field.Save(new PlcFieldSettings(PlcOptions.FakeMode, 1, "M420")));
            // Not applied in the running client: a restart is needed.
            Assert.True(field.RestartPending);
            Assert.Equal(-1, Effective(first).LogicalStationNumber);
        }

        using (var restarted = Start(installation))
        {
            var options = Effective(restarted);
            Assert.Equal((PlcOptions.FakeMode, 1, "M420", PlcOptions.SignalOnOnly),
                (options.Mode, options.LogicalStationNumber, options.RejectDevice, options.RejectSignalBehaviour));
            Assert.False(restarted.GetRequiredService<PlcFieldConfiguration>().RestartPending);
        }

        using var elsewhere = Start(other);
        Assert.Equal((-1, ""), (Effective(elsewhere).LogicalStationNumber, Effective(elsewhere).RejectDevice));
    }

    [Fact]
    public void A_saved_mx_component_mode_stays_mx_component_without_the_approval_and_shows_why_it_writes_nothing()
    {
        var installation = FakeStation.NewStateDirectory();
        Assert.Null(new PlcSettingsStore(installation).Save(Station1M420));

        using (var unapproved = Start(installation))
        {
            var options = Effective(unapproved);
            Assert.Equal(PlcOptions.MxComponentMode, options.Mode);
            Assert.False(options.RealDeviceWriteApproved);
            Assert.Contains("real-write approval", options.WriteBlockReason);
            Assert.IsType<MxComponentRejectDriver>(unapproved.GetRequiredService<IRejectDriver>());
        }

        using var approved = Start(installation, new() { ["Plc:RealDeviceWriteApproved"] = "true" });
        var effective = Effective(approved);
        Assert.Equal((PlcOptions.MxComponentMode, 1, "M420"), (effective.Mode, effective.LogicalStationNumber, effective.RejectDevice));
        // The remaining gates still hold: no engineering readiness confirmation, no Reject time window.
        Assert.Contains("readiness confirmation", effective.WriteBlockReason);
    }

    [Fact]
    public void Only_an_explicit_fake_selection_uses_the_fakeplc()
    {
        var installation = FakeStation.NewStateDirectory();
        Assert.Null(new PlcSettingsStore(installation).Save(new PlcFieldSettings(PlcOptions.FakeMode, 1, "M420")));
        using var provider = Start(installation);
        Assert.IsType<FakePlc>(provider.GetRequiredService<IRejectDriver>());
    }

    private static void WriteEngineering(string installation, string json)
    {
        Directory.CreateDirectory(installation);
        File.WriteAllText(Path.Combine(installation, PlcEngineeringStore.FileName), json);
    }

    [Fact]
    public void The_engineering_record_fills_the_two_engineering_gates_and_nothing_else()
    {
        var installation = FakeStation.NewStateDirectory();
        Assert.Null(new PlcSettingsStore(installation).Save(Station1M420));
        WriteEngineering(installation,
            """{"Format":1,"FieldInterfaceConfirmed":true,"RejectTimeWindowMilliseconds":1500,"ConfirmedBy":"PLC engineer (synthetic)","SetAtUtc":"2026-10-21T06:00:00Z"}""");

        using (var unapproved = Start(installation))
        {
            var options = Effective(unapproved);
            Assert.Equal((true, 1500), (options.FieldInterfaceConfirmed, options.RejectTimeWindowMilliseconds));
            // No approval comes from a file: still blocked by the per-start approval.
            Assert.Contains("real-write approval", options.WriteBlockReason);
        }

        using var approved = Start(installation, new() { ["Plc:RealDeviceWriteApproved"] = "true" });
        Assert.Null(Effective(approved).WriteBlockReason);
    }

    [Fact]
    public void A_missing_window_keeps_writes_blocked_and_no_window_is_assumed()
    {
        var installation = FakeStation.NewStateDirectory();
        Assert.Null(new PlcSettingsStore(installation).Save(Station1M420));
        WriteEngineering(installation,
            """{"Format":1,"FieldInterfaceConfirmed":true,"RejectTimeWindowMilliseconds":0,"ConfirmedBy":"PLC engineer (synthetic)","SetAtUtc":"2026-10-21T06:00:00Z"}""");
        using var provider = Start(installation, new() { ["Plc:RealDeviceWriteApproved"] = "true" });
        Assert.Equal(0, Effective(provider).RejectTimeWindowMilliseconds);
        Assert.Contains("Reject time window", Effective(provider).WriteBlockReason);
    }

    [Fact]
    public void An_engineering_record_that_carries_an_approval_is_unreadable_and_nothing_in_it_is_used()
    {
        var installation = FakeStation.NewStateDirectory();
        WriteEngineering(installation,
            """{"Format":1,"FieldInterfaceConfirmed":true,"RejectTimeWindowMilliseconds":1500,"ConfirmedBy":"x","SetAtUtc":"t","RealDeviceWriteApproved":true}""");
        using var provider = Start(installation);
        Assert.Equal(SavedPlcSettingsState.Unreadable, provider.GetRequiredService<PlcFieldConfiguration>().Engineering.State);
        Assert.Equal((false, 0, false), (Effective(provider).FieldInterfaceConfirmed, Effective(provider).RejectTimeWindowMilliseconds, Effective(provider).RealDeviceWriteApproved));
    }

    [Fact]
    public void Explicit_startup_values_win_over_the_saved_ones()
    {
        var installation = FakeStation.NewStateDirectory();
        Assert.Null(new PlcSettingsStore(installation).Save(Station1M420));
        using var provider = Start(installation, new() { ["Plc:Mode"] = "Fake", ["Plc:RejectDevice"] = "M430" });
        var options = Effective(provider);
        Assert.Equal((PlcOptions.FakeMode, 1, "M430"), (options.Mode, options.LogicalStationNumber, options.RejectDevice));
    }

    [Theory]
    [InlineData("MxComponent", "", "M420")]
    [InlineData("MxComponent", "1", "")]
    [InlineData("MxComponent", "1024", "M420")]
    [InlineData("MxComponent", "1", "X420")]
    [InlineData("MxComponent", "-1", "M420")]
    [InlineData("Fake", "x", "")]
    [InlineData("Other", "1", "M420")]
    public void Invalid_entries_are_refused_without_repeating_them(string mode, string station, string device)
    {
        var problems = PlcFieldSettings.Validate(mode, station, device, out var settings);
        Assert.Null(settings);
        Assert.NotEmpty(problems);
        Assert.All(problems, p => Assert.DoesNotContain("X420", p, StringComparison.Ordinal));
    }

    [Fact]
    public void A_file_that_carries_an_approval_or_anything_else_is_unreadable_and_nothing_is_used()
    {
        var installation = FakeStation.NewStateDirectory();
        Directory.CreateDirectory(installation);
        File.WriteAllText(Path.Combine(installation, PlcSettingsStore.FileName),
            """{"Format":1,"Mode":"MxComponent","LogicalStationNumber":1,"RejectDevice":"M420","RejectSignalBehaviour":"OnOnly","RealDeviceWriteApproved":true}""");
        using var provider = Start(installation);
        var field = provider.GetRequiredService<PlcFieldConfiguration>();
        Assert.Equal(SavedPlcSettingsState.Unreadable, field.LoadedAtStart.State);
        Assert.Equal((PlcOptions.FakeMode, -1, false), (Effective(provider).Mode, Effective(provider).LogicalStationNumber, Effective(provider).RealDeviceWriteApproved));
    }

    [Fact]
    public void The_saved_file_holds_the_three_values_and_the_fixed_on_only_behaviour_only()
    {
        var installation = FakeStation.NewStateDirectory();
        Assert.Null(new PlcSettingsStore(installation).Save(Station1M420));
        var text = File.ReadAllText(Path.Combine(installation, PlcSettingsStore.FileName));
        Assert.Contains("\"RejectSignalBehaviour\": \"OnOnly\"", text);
        Assert.DoesNotContain("Approved", text, StringComparison.Ordinal);
        Assert.DoesNotContain("FieldInterface", text, StringComparison.Ordinal);
        Assert.Equal(Station1M420, new PlcSettingsStore(installation).Load().Settings);
        Assert.DoesNotContain("RejectPulseMilliseconds", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_10_signal_with_its_pulse_time_is_saved_loaded_and_applied_at_the_next_start()
    {
        Assert.Empty(PlcFieldSettings.Validate(PlcOptions.MxComponentMode, "1", "y5", out var pulse, PlcOptions.SignalPulse, "300"));
        Assert.Equal(new PlcFieldSettings(PlcOptions.MxComponentMode, 1, "Y5", PlcOptions.SignalPulse, 300), pulse);
        foreach (var bad in new[] { "", "19", "5001", "1.5", "abc", "-200" })
        {
            Assert.NotEmpty(PlcFieldSettings.Validate(PlcOptions.MxComponentMode, "1", "M420", out var refused, PlcOptions.SignalPulse, bad));
            Assert.Null(refused);
        }

        var installation = FakeStation.NewStateDirectory();
        using (var first = Start(installation))
        {
            Assert.Null(first.GetRequiredService<PlcFieldConfiguration>().Save(pulse!));
        }

        Assert.Contains("\"RejectPulseMilliseconds\": 300", File.ReadAllText(Path.Combine(installation, PlcSettingsStore.FileName)));
        using var restarted = Start(installation);
        var options = Effective(restarted);
        Assert.Equal((PlcOptions.MxComponentMode, "Y5", PlcOptions.SignalPulse, 300),
            (options.Mode, options.RejectDevice, options.RejectSignalBehaviour, options.RejectPulseMilliseconds));
        Assert.True(options.RejectSignalConfirmed);
    }
}
