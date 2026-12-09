using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Machine;
using Xunit;

namespace SmartTrack.ClientCore.Tests;

public sealed class MachineProfileTests
{
    // The first row of that name (DISPENSE and LABEL are on Main and on Setting, as on the HMI).
    private static MachineItem Find(string name) => BuiltInProfiles.Fuka.Items.First(item => item.Name == name);

    private static Dictionary<string, short> Words(MachineProfile profile, params (string Device, int Value)[] values)
    {
        var words = profile.Words().ToDictionary(device => device, _ => (short)0, StringComparer.Ordinal);
        foreach (var (device, value) in values)
        {
            words[device] = unchecked((short)value);
        }

        return words;
    }

    [Fact]
    public void The_built_in_FUKA_profile_is_valid()
    {
        Assert.Empty(BuiltInProfiles.Fuka.Problems());
        Assert.Equal(20, BuiltInProfiles.Fuka.Items.Count(item => item.Kind == MachineItemKind.Alarm));
    }

    [Fact]
    public void Without_the_HMI_Smart_Track_sets_the_motor_speed_label_length_and_label_offset()
    {
        var profile = BuiltInProfiles.FukaNoHmi;
        Assert.Empty(profile.Problems());
        Assert.All(profile.Items.Where(item => item.Address is "D160" or "D161" or "D166"), item =>
        {
            Assert.Equal(MachineItemKind.Setting, item.Kind);
            Assert.Equal(3, item.Level);
        });
        Assert.DoesNotContain(profile.Items, item => item.Address is "D251");
        // With the HMI they are only shown (the HMI writes its own values to D160 and D161 all the time).
        Assert.All(BuiltInProfiles.Fuka.Items.Where(item => item.Address is "D160" or "D161" or "D166"),
            item => Assert.Equal(MachineItemKind.Value, item.Kind));

        // 20 m/min as the HMI converts it ($M210 × 3200 ÷ 2074 ÷ 6 = 5143 pulses per second), 100 mm as 1543 pulses.
        var speed = profile.Items.First(item => item.Address == "D160");
        Assert.Equal(5143, MachineCommand.Set(speed, 20).Command!.Writes.Single().Value);
        var length = profile.Items.First(item => item.Address == "D161");
        Assert.Equal(1543, MachineCommand.Set(length, 100).Command!.Writes.Single().Value);
    }

    [Fact]
    public void The_recipe_and_the_PPM_are_in_the_top_bar_and_only_numbers_can_be()
    {
        foreach (var profile in BuiltInProfiles.All)
        {
            Assert.Equal(["D250"], profile.Items.Where(item => item.Bar == MachineBarPlace.Left).Select(item => item.Address));
            Assert.Equal(["D12"], profile.Items.Where(item => item.Bar == MachineBarPlace.Right).Select(item => item.Address));
        }

        var lamp = new MachineItem { Name = "Running", Kind = MachineItemKind.Lamp, Address = "M12", Bar = MachineBarPlace.Right };
        Assert.Contains(MachineProfile.ItemProblems(lamp), problem => problem.Contains("top bar", StringComparison.Ordinal));
    }

    [Fact]
    public void Alarms_are_the_bits_of_D100_and_D101_in_HMI_order()
    {
        var reading = MachineReading.Decode(BuiltInProfiles.Fuka, Words(BuiltInProfiles.Fuka, ("D100", 1 << 9), ("D101", 1 << 3)));

        Assert.Equal(["Top Label Low Alarm", "Conveyor Stop"], reading.ActiveAlarms.Select(value => value.Item.Name));
    }

    [Fact]
    public void Int32_float_scale_and_texts_are_decoded()
    {
        var reading = MachineReading.Decode(BuiltInProfiles.Fuka,
            Words(BuiltInProfiles.Fuka, ("D130", 0x86A0), ("D131", 0x0001), ("D20", 1000), ("D45", 2), ("D236", 0), ("D237", 0x437A)));

        Assert.Equal(100_000, reading.Of(Find("Product counter"))!.Number);
        Assert.Equal(0.781, reading.Of(BuiltInProfiles.Fuka.Items.Single(item => item.Address == "D20"))!.Number!.Value, 6);
        Assert.Equal("Axis homing", reading.Of(BuiltInProfiles.Fuka.Items.Single(item => item.Address == "D45"))!.Text);
        Assert.Equal(250, reading.Of(Find("Weight"))!.Number);
    }

    [Fact]
    public void Bits_of_X_are_read_in_octal_blocks()
    {
        var reading = MachineReading.Decode(BuiltInProfiles.Fuka, Words(BuiltInProfiles.Fuka, ("X0", 1 << 8), ("X20", 1), ("M0", 1 << 12)));

        Assert.True(reading.Of(Find("Label end switch"))!.On);   // X10 = bit 8 of the block X0..X17
        Assert.True(reading.Of(Find("Camera OK signal"))!.On);
        Assert.True(reading.Of(Find("Running"))!.On);
        Assert.False(reading.Of(Find("Machine OK"))!.On);
    }

    [Theory]
    [InlineData("D100", true)]
    [InlineData("D100.F", true)]
    [InlineData("M8000", true)]
    [InlineData("X17", true)]
    [InlineData("X18", false)]
    [InlineData("M12.3", false)]
    [InlineData("D", false)]
    [InlineData("SM400", true)]
    [InlineData("SD210.3", true)]
    [InlineData("SM400.1", false)]
    [InlineData("W10", false)]
    public void Addresses_are_checked(string text, bool valid) => Assert.Equal(valid, MachineAddress.Parse(text) is not null);

    [Fact]
    public void A_switch_on_X_or_a_value_on_M_is_refused()
    {
        var profile = new MachineProfile
        {
            Name = "Test",
            Items =
            [
                new MachineItem { Name = "Start", Kind = MachineItemKind.Switch, Address = "X0" },
                new MachineItem { Name = "Time", Kind = MachineItemKind.Setting, Address = "M2" },
                new MachineItem { Name = "Mode", Kind = MachineItemKind.Value, Address = "D10", Texts = "0=Off;On" },
            ],
        };

        Assert.Equal(3, profile.Problems().Count);
    }

    [Fact]
    public void A_setting_is_written_as_shown_divided_by_scale_and_checked_against_its_bounds()
    {
        var timer = new MachineItem { Name = "Timer", Kind = MachineItemKind.Setting, Address = "D1000", Scale = 0.1, Decimals = 1, Minimum = 0, Maximum = 60 };

        var (command, _) = MachineCommand.Set(timer, 5.5);
        var (refused, problem) = MachineCommand.Set(timer, 61);

        Assert.Equal([("D1000", (short)55)], command!.Writes);
        Assert.Null(refused);
        Assert.NotNull(problem);
    }

    [Fact]
    public void A_32_bit_reset_writes_both_registers()
    {
        var (command, _) = MachineCommand.Set(Find("System labels"), 0);

        Assert.Equal([("D152", (short)0), ("D153", (short)0)], command!.Writes);
        Assert.Equal("reset", command.Operation);
    }

    [Fact]
    public void A_profile_survives_Excel_export_and_import()
    {
        var path = Path.Combine(Path.GetTempPath(), $"machine-profile-{Guid.NewGuid():N}.xlsx");
        try
        {
            MachineProfileExcel.Write(BuiltInProfiles.Fuka, path);
            var (items, problems) = MachineProfileExcel.Read(path);

            Assert.Empty(problems);
            Assert.Equal(BuiltInProfiles.Fuka.Items, items);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Saved_profiles_are_listed_after_the_built_in_one_and_the_built_in_one_is_not_written()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"machine-profiles-{Guid.NewGuid():N}");
        try
        {
            var store = new MachineProfileStore(folder);
            var copy = BuiltInProfiles.Fuka with { Id = MachineProfileStore.NewId(), Name = "Line 2", BuiltIn = false };

            Assert.NotNull(store.Save(BuiltInProfiles.Fuka));
            Assert.Null(store.Save(copy));
            Assert.Equal([BuiltInProfiles.AuraplexId, BuiltInProfiles.FukaId, BuiltInProfiles.FukaNoHmiId, copy.Id], store.List().Select(profile => profile.Id));
            Assert.Equal(copy.Items, store.Find(copy.Id).Items);
            Assert.Null(store.Delete(copy.Id));
            Assert.Same(BuiltInProfiles.Fuka, store.Find(copy.Id));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}

public sealed class MachineCommandTests
{
    // The first row of that name (DISPENSE and LABEL are on Main and on Setting, as on the HMI).
    private static MachineItem Find(string name) => BuiltInProfiles.Fuka.Items.First(item => item.Name == name);

    private static MachineMonitor Simulated(bool control) =>
        new(new SimulatedMachineReader(TimeProvider.System), TimeProvider.System, new MachineOptions { ControlEnabled = control });

    [Fact]
    public async Task The_simulated_machine_is_read_with_the_built_in_profile()
    {
        using var monitor = Simulated(control: false);

        var reading = await monitor.ReadAsync(CancellationToken.None);

        Assert.True(monitor.IsSimulated);
        Assert.True(reading.Of(Find("Running"))!.On);
        // Recipe 1: one the built-in recipe list has (3 showed "not in the list").
        Assert.Equal(1, reading.Of(Find("Recipe no."))!.Number);
    }

    [Fact]
    public async Task Operating_is_refused_unless_allowed()
    {
        using var monitor = Simulated(control: false);

        var result = await monitor.SendAsync(MachineCommand.Switch(Find("LABEL"), false), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.True((await monitor.ReadAsync(CancellationToken.None)).Of(Find("LABEL"))!.On);
    }

    [Fact]
    public async Task A_switch_is_written_and_checked()
    {
        using var monitor = Simulated(control: true);

        var result = await monitor.SendAsync(MachineCommand.Switch(Find("LABEL"), false), CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.False((await monitor.ReadAsync(CancellationToken.None)).Of(Find("LABEL"))!.On);
    }

    [Fact]
    public async Task A_counter_reset_starts_the_counter_at_zero()
    {
        using var monitor = Simulated(control: true);

        var result = await monitor.SendAsync(MachineCommand.Set(Find("Product counter"), 0).Command!, CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(0, (await monitor.ReadAsync(CancellationToken.None)).Of(Find("Product counter"))!.Number);
    }

    [Fact]
    public async Task A_setting_of_another_profile_is_written_and_read_back()
    {
        var timer = new MachineItem { Name = "Timer", Kind = MachineItemKind.Setting, Address = "D1000", Scale = 0.1, Decimals = 1 };
        var profile = new MachineProfile { Id = "p-test", Name = "Test", Items = [timer] };
        using var monitor = new MachineMonitor(new SimulatedMachineReader(TimeProvider.System), TimeProvider.System,
            new MachineOptions { ControlEnabled = true }, profile);

        var result = await monitor.SendAsync(MachineCommand.Set(timer, 5).Command!, CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.Equal("5.0", (await monitor.ReadAsync(CancellationToken.None)).Of(timer)!.Text);
    }
}

public sealed class MachineRecipeTests
{
    private static readonly ProductResponse Product = new() { Id = Guid.NewGuid(), FactoryId = Guid.NewGuid(), Code = "P-01", Name = "Product 1" };

    private static CustomFieldResponse Detail(string name, string value, DateTimeOffset? created = null) => new()
    {
        Id = Guid.NewGuid(), FactoryId = Product.FactoryId, Scope = "PRODUCT", TargetId = Product.Id, Name = name, Value = value,
        Enabled = true, VersionNumber = 1, CreatedAt = created ?? DateTimeOffset.UnixEpoch,
    };

    private static MachineOptions Options(bool follows = true, bool control = true) =>
        new() { RecipeFollowsProduct = follows, ControlEnabled = control };

    [Fact]
    public void The_product_detail_becomes_D251_then_a_press_of_M231()
    {
        var offer = MachineRecipe.For(Options(), BuiltInProfiles.Fuka, Product, [Detail("machinerecipe", "3")]);

        Assert.Equal(3, offer.Recipe);
        Assert.Equal([("D251", (short)3)], offer.Command!.Writes);
        Assert.Equal("M231", offer.Command.Trigger);
        Assert.Equal("recipe", offer.Command.Operation);
    }

    [Fact]
    public void Nothing_is_offered_when_off_and_a_reason_is_given_otherwise()
    {
        Assert.Null(MachineRecipe.For(Options(follows: false), BuiltInProfiles.Fuka, Product, [Detail("MachineRecipe", "3")]).Message);
        Assert.Null(MachineRecipe.For(Options(control: false), BuiltInProfiles.Fuka, Product, [Detail("MachineRecipe", "3")]).Command);
        Assert.NotNull(MachineRecipe.For(Options(), BuiltInProfiles.Fuka, Product, []).Message);
        Assert.NotNull(MachineRecipe.For(Options(), BuiltInProfiles.Fuka, Product, [Detail("MachineRecipe", "three")]).Message);
        Assert.NotNull(MachineRecipe.For(Options(), BuiltInProfiles.Fuka, Product, [Detail("MachineRecipe", "0")]).Message); // below Minimum 1
        Assert.NotNull(MachineRecipe.For(Options(), new MachineProfile { Name = "No recipe" }, Product, [Detail("MachineRecipe", "3")]).Message);
    }

    [Fact]
    public async Task A_recipe_is_written_then_its_trigger_pressed()
    {
        var reader = new RecordingReader();
        using var monitor = new MachineMonitor(reader, TimeProvider.System, Options(), BuiltInProfiles.Fuka);
        var offer = MachineRecipe.For(Options(), BuiltInProfiles.Fuka, Product, [Detail("MachineRecipe", "7")]);

        var result = await monitor.SendAsync(offer.Command!, CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(["D251=7", "M231=1", "M231=0"], reader.Writes);
    }

    [Fact]
    public async Task Smart_Tracks_recipe_writes_every_value_and_the_number_then_presses_MOVE_ALL()
    {
        var profile = BuiltInProfiles.FukaNoHmi;
        var recipe = Assert.Single(BuiltInProfiles.Recipes(profile));
        Assert.Equal("1 · FUKA", recipe.Title);
        // Every yellow box of the machine (29 settings) and Setting 3 (30 of Smart Track's own words, $M400..$M429).
        Assert.Equal(59, MachineRecipes.Fields(profile).Count);
        Assert.True(MachineRecipes.Kept(profile));
        Assert.False(MachineRecipes.Kept(BuiltInProfiles.Fuka));

        var reader = new RecordingReader();
        using var monitor = new MachineMonitor(reader, TimeProvider.System, Options(), profile);
        var (command, problem) = MachineRecipes.Load(profile, recipe);
        Assert.Null(problem);

        var result = await monitor.SendAsync(command!, CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        // Motor speed 20 m/min and label length 100 mm in pulses, acceleration 30 ms, then the number, then MOVE ALL.
        Assert.Contains("D160=5143", reader.Writes);
        Assert.Contains("D161=1543", reader.Writes);
        Assert.Contains("D134=30", reader.Writes);
        Assert.Equal(["D250=1", "M207=1", "M207=0"], reader.Writes.TakeLast(3));
        Assert.DoesNotContain(reader.Writes, write => write.StartsWith("D150=", StringComparison.Ordinal)); // the HMI's macro overwrote the counters
        // Setting 3 is kept by Smart Track, never sent to the PLC.
        Assert.DoesNotContain(reader.Writes, write => write.StartsWith('$'));
        Assert.Equal(0, monitor.Memory.Read(["$M400"])["$M400"]);

        // The machine as loaded: not changed; then the speed is changed on the page: MODIFIED.
        var reading = await monitor.ReadAsync(CancellationToken.None);
        Assert.Empty(MachineRecipes.Changed(profile, recipe, reading));
        await reader.WriteAsync([("D160", 6000)], CancellationToken.None);
        reading = await monitor.ReadAsync(CancellationToken.None);
        Assert.Equal(["D160"], MachineRecipes.Changed(profile, recipe, reading).Select(field => field.Address));
        // COPY keeps the machine's values.
        Assert.Equal(6000 * 207.4 / 3200 * 60 / 1000, MachineRecipes.Current(profile, reading)!["D160"], 3);
    }

    [Fact]
    public async Task Setting_3_and_the_recipe_page_are_as_on_the_HMI_and_kept_by_Smart_Track()
    {
        var profile = BuiltInProfiles.FukaNoHmi;
        var tabs = MachinePageLayout.Choices(profile);
        Assert.Equal(["Setting 2", "Setting 3", "Recipe"], tabs.SkipWhile(tab => tab != "Setting 2").Take(3));
        // MECHANICAL SETTINGS: 1A..1F in $M400..$M405, then 2A in $M406 … 5F in $M429.
        var mechanical = profile.Items.Where(item => MachineProfile.TabOf(item.Group) == "Setting 3").ToList();
        Assert.Equal(30, mechanical.Count);
        Assert.Equal(("1A", "$M400"), (mechanical[0].Name, mechanical[0].Address));
        Assert.Equal(("2A", "$M406"), (mechanical[6].Name, mechanical[6].Address));
        Assert.Equal(("5F", "$M429"), (mechanical[29].Name, mechanical[29].Address));
        // The recipe page: its head, then LABEL DISPENSER (9), CATCHER DEVICE (7), AUTO AXIS (8), SYSTEM (5) and MECHANICAL
        // SETTINGS (30): the recipe's values, not read from the PLC.
        var page = profile.Items.Where(item => MachineProfile.TabOf(item.Group) == "Recipe").ToList();
        Assert.Equal(60, page.Count);
        Assert.Equal(MachineRecipes.Fields(profile).Select(MachineRecipes.Key).Order(),
            page.Where(item => item.Kind == MachineItemKind.Setting).Select(MachineRecipes.Key).Order());
        Assert.True(page.All(item => item.RecipeValue));
        // The machine's recipe number is still the Main page's row (read from D250), not the page's head.
        Assert.False(MachineRecipes.NumberRow(profile)!.RecipeValue);
        Assert.Contains("D250", profile.Words());

        // Setting 3 changes with operating off and nothing connected (only Smart Track's memory is written).
        var reader = new RecordingReader();
        using var monitor = new MachineMonitor(reader, TimeProvider.System, new MachineOptions { ControlEnabled = false }, profile);
        var (command, _) = MachineCommand.Set(mechanical[0], 125);
        Assert.True((await monitor.SendAsync(command!, CancellationToken.None)).Ok);
        Assert.Empty(reader.Writes);
        Assert.Equal(125, monitor.ReadMemory().Of(mechanical[0])!.Number);
        // A setting of the machine still needs operating allowed.
        var (speed, _) = MachineCommand.Set(profile.Items.First(item => item.Address == "D160" && !item.RecipeValue), 20);
        Assert.False((await monitor.SendAsync(speed!, CancellationToken.None)).Ok);
    }

    [Fact]
    public void Auraplex_is_FUKA_without_HMI_without_Setting_2_and_its_recipe_has_only_known_defaults()
    {
        var profile = BuiltInProfiles.Auraplex;
        Assert.Empty(profile.Problems());
        Assert.DoesNotContain("Setting 2", MachinePageLayout.Choices(profile));
        Assert.DoesNotContain(profile.Items, item => item.Address is "D234" or "D232" or "D238" or "D239" or "D236");
        Assert.Equal(55, MachineRecipes.Fields(profile).Count);
        var recipe = Assert.Single(BuiltInProfiles.Recipes(profile));
        Assert.Equal("1 · AURAPLEX", recipe.Title);
        // No made-up value for an axis speed: LOAD TO MAIN leaves it as it is.
        Assert.False(recipe.Values.ContainsKey("D268"));
        Assert.DoesNotContain(MachineRecipes.Load(profile, recipe).Command!.Writes, write => write.Device == "D268");
    }

    [Fact]
    public void The_zeros_0_11_36_gave_values_without_a_default_are_dropped_when_read()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"machine-recipes-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, MachineRecipeStore.FolderName));
            File.WriteAllText(Path.Combine(folder, MachineRecipeStore.FolderName, "builtin-fuka-mc3-nohmi.json"),
                """{"Format":1,"Recipes":[{"Number":1,"Name":"FUKA","Values":{"D160":25,"D268":0,"D260":120,"D164":0}}]}""");
            var recipe = new MachineRecipeStore(folder).List(BuiltInProfiles.FukaNoHmi).Single();
            Assert.False(recipe.Values.ContainsKey("D268"));
            Assert.Equal(120, recipe.Values["D260"]);
            Assert.Equal(25, recipe.Values["D160"]);
            Assert.Equal(0, recipe.Values["D164"]);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void Values_typed_without_the_PLC_are_kept_for_their_profile_until_written()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"machine-pending-{Guid.NewGuid():N}");
        try
        {
            var memory = new MachineMemory(folder);
            memory.AddPending("p1", [("D160", 5143), ("D161", 1543)]);
            // Kept across a restart, only for its profile.
            var again = new MachineMemory(folder);
            Assert.Equal(2, again.Pending("p1").Count);
            Assert.Empty(again.Pending("p2"));
            // Typed again before it was written: not forgotten.
            again.AddPending("p1", [("D161", 1600)]);
            again.ClearPending("p1", [("D160", 5143), ("D161", 1543)]);
            Assert.Equal(new Dictionary<string, short> { ["D161"] = 1600 }, again.Pending("p1"));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void A_missing_value_or_number_is_refused_and_the_product_loads_its_recipe_from_the_list()
    {
        var profile = BuiltInProfiles.FukaNoHmi;
        var recipe = BuiltInProfiles.Recipes(profile)[0];
        // A value the recipe does not keep is left as it is on the machine.
        var partial = recipe with { Values = recipe.Values.Where(pair => pair.Key != "D161").ToDictionary() };
        var (loaded, refused) = MachineRecipes.Load(profile, partial);
        Assert.Null(refused);
        Assert.DoesNotContain(loaded!.Writes, write => write.Device == "D161");
        Assert.Contains("left as they are", loaded.Text, StringComparison.Ordinal);

        var offer = MachineRecipe.For(Options(), profile, Product, [Detail("MachineRecipe", "1")], [recipe]);
        Assert.Equal("M207", offer.Command!.Trigger);
        Assert.Contains("no recipe 2", MachineRecipe.For(Options(), profile, Product, [Detail("MachineRecipe", "2")], [recipe]).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Recipes_are_kept_per_profile_and_a_profile_without_a_file_starts_with_its_built_in_ones()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"machine-recipes-{Guid.NewGuid():N}");
        try
        {
            var store = new MachineRecipeStore(folder);
            var profile = BuiltInProfiles.FukaNoHmi;
            Assert.Equal(["1 · FUKA"], store.List(profile).Select(recipe => recipe.Title));
            Assert.Empty(store.List(BuiltInProfiles.Fuka));

            var second = new MachineRecipeEntry(2, "FUKA changed", new Dictionary<string, double> { ["D160"] = 25 });
            Assert.Null(store.Save(profile, [.. store.List(profile), second]));
            Assert.Equal(["1 · FUKA", "2 · FUKA changed"], store.List(profile).Select(recipe => recipe.Title));
            Assert.Equal(25, store.List(profile)[1].Values["D160"]);

            Assert.NotNull(store.Save(profile, [second, second]));
            Assert.NotNull(store.Save(profile, [second with { Number = 0 }]));
            Assert.NotNull(store.Save(profile, [second with { Name = " " }]));
            // Every recipe deleted: none, not the built-in one again.
            Assert.Null(store.Save(profile, []));
            Assert.Empty(store.List(profile));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    private sealed class RecordingReader : IMachineWordReader
    {
        private readonly Dictionary<string, short> _words = new(StringComparer.Ordinal);

        public List<string> Writes { get; } = [];

        public string Source => "test";

        public bool IsSimulated => true;

        public Task<IReadOnlyDictionary<string, short>> ReadAsync(IReadOnlyList<string> devices, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, short>>(devices.ToDictionary(device => device, device => _words.GetValueOrDefault(device)));

        public Task WriteAsync(IReadOnlyList<(string Device, short Value)> values, CancellationToken cancellationToken)
        {
            foreach (var (device, value) in values)
            {
                Writes.Add($"{device}={value}");
                _words[device] = value;
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}

public sealed class MachinePageLayoutTests
{
    [Fact]
    public void All_keeps_values_left_and_alarms_and_lamps_right()
    {
        var (left, right) = MachinePageLayout.Arrange(BuiltInProfiles.Fuka, MachinePageLayout.All);

        Assert.Equal(["Main / Main menu", "Main / Auto axis", "Main / Label, reject and BTJD", "Setting / Label dispense setting",
            "Setting / Reject and camera", "Setting 2 / Weight setting", "Setting 2 / Weight", "Auto axis / Vertical Axis",
            "Auto axis / Horizontal Axis", "Auto axis / Centering Horizontal Axis", "Auto axis / Max axis setting", "Auto axis / All axes",
            "Counters / Total counter data & inverter setting", "System / System setting", "System / Dispenser roller setting"], left);
        Assert.Equal(["IO list / Inputs (X)", "IO list / Outputs (Y)", "Alarms"], right);
        Assert.Equal(["Main", "Setting", "Setting 2", "Auto axis", "Counters", "IO list", "System", "Alarms"], MachinePageLayout.Choices(BuiltInProfiles.Fuka));
    }

    [Fact]
    public void A_new_panel_follows_the_other_rows_of_its_tab()
    {
        var added = new MachineItem { Group = "Setting / Reject", Name = "Lamp", Kind = MachineItemKind.Lamp, Address = "M1" };
        var rows = MachinePageEdit.Add(BuiltInProfiles.Fuka.Items, added);
        var groups = MachinePageEdit.Groups(rows).ToList();
        Assert.Equal(groups.IndexOf("Setting / Reject and camera") + 1, groups.IndexOf("Setting / Reject"));
        Assert.Equal(["Setting / Label dispense setting", "Setting / Reject and camera", "Setting / Reject"],
            MachinePageLayout.Arrange(BuiltInProfiles.Fuka with { Items = rows }, "Setting").Left);
    }

    [Fact]
    public void A_tab_shows_its_panels_and_while_editing_each_panel_is_a_tab()
    {
        var choices = MachinePageLayout.Choices(BuiltInProfiles.Fuka);
        Assert.Equal(1, choices.Count(choice => choice == "Auto axis"));
        Assert.DoesNotContain(choices, choice => choice.Contains(" / ", StringComparison.Ordinal));
        var axis = MachinePageLayout.Arrange(BuiltInProfiles.Fuka, "Auto axis").Left;
        Assert.Equal(["Auto axis / Vertical Axis", "Auto axis / Horizontal Axis", "Auto axis / Centering Horizontal Axis",
            "Auto axis / Max axis setting", "Auto axis / All axes"], axis);
        // Two panels side by side, as on the HMI screen; the odd last one (HOME ALL… HOMING SPEED, JOG SPEED) on the whole width.
        Assert.Equal([2, 2, 1], MachinePageLayout.Rows(axis, twoColumns: true).Select(row => row.Count));
        Assert.All(MachinePageLayout.Rows(axis, twoColumns: false), row => Assert.Single(row));
        Assert.True(MachinePageLayout.Paired(BuiltInProfiles.Fuka, "Main / Main menu", twoColumns: true));
        Assert.False(MachinePageLayout.Paired(BuiltInProfiles.Fuka, "Main / Label, reject and BTJD", twoColumns: true));
        Assert.False(MachinePageLayout.Paired(BuiltInProfiles.Fuka, "Alarms", twoColumns: true));
        Assert.Contains("Auto axis / Vertical Axis", MachinePageLayout.Choices(BuiltInProfiles.Fuka, editing: true));
        // A panel chosen while editing opens its tab afterwards; a tab chosen before editing opens its first group.
        Assert.Equal("Auto axis", MachinePageLayout.Normalize(BuiltInProfiles.Fuka, "Auto axis / Horizontal Axis"));
        Assert.Equal("Auto axis / Vertical Axis", MachinePageLayout.Normalize(BuiltInProfiles.Fuka, "Auto axis", editing: true));
        Assert.Equal("Vertical Axis", MachineProfile.PanelOf("Auto axis / Vertical Axis"));
        Assert.Equal("", MachineProfile.PanelOf("Auto axis"));
        var home = BuiltInProfiles.Fuka.Items.First(item => item.Address == "M201");
        Assert.Equal("Horizontal Axis › HOME", home.Title);
        Assert.Equal("Horizontal Axis › HOME (press)", MachineCommand.Press(home).Text);
    }

    [Fact]
    public void One_group_is_shown_alone_on_the_whole_width()
    {
        Assert.Contains("Alarms", MachinePageLayout.Choices(BuiltInProfiles.Fuka));
        Assert.Contains("Counters", MachinePageLayout.Choices(BuiltInProfiles.Fuka));

        var (left, right) = MachinePageLayout.Arrange(BuiltInProfiles.Fuka, "Counters");

        Assert.Equal(["Counters / Total counter data & inverter setting"], left);
        Assert.Empty(right);
    }

    [Fact]
    public void The_page_opens_on_the_first_group_like_an_HMI_on_its_main_screen()
    {
        Assert.Equal("Main", MachinePageLayout.Normalize(BuiltInProfiles.Fuka, null));
        Assert.Equal("Main", MachinePageLayout.Normalize(BuiltInProfiles.Fuka, "Gone"));
        Assert.Equal("Alarms", MachinePageLayout.Normalize(BuiltInProfiles.Fuka, "Alarms"));
        Assert.Equal("Counters", MachinePageLayout.Normalize(BuiltInProfiles.Fuka, "Counters"));
        Assert.Equal(MachinePageLayout.All, MachinePageLayout.Normalize(BuiltInProfiles.Fuka, MachinePageLayout.All));

        var single = new MachineProfile { Name = "One", Items = [new() { Group = "Values", Name = "A", Kind = MachineItemKind.Value, Address = "D1" }] };
        Assert.Equal(MachinePageLayout.All, MachinePageLayout.Normalize(single, null));
    }

    [Fact]
    public void The_alarm_groups_buttons_go_to_the_alarm_strip()
    {
        Assert.True(MachinePageLayout.AlarmPanel(BuiltInProfiles.Fuka.Groups().Single(group => group.Group == "Alarms").Items));
        Assert.False(MachinePageLayout.AlarmPanel([new() { Name = "Go", Kind = MachineItemKind.Button, Address = "M1" }]));
        Assert.Equal(["ALARM RESET", "BUZZER RESET"], MachinePageLayout.AlarmButtons(BuiltInProfiles.Fuka).Select(item => item.Name));
    }

    [Fact]
    public void The_choice_is_kept_per_profile_and_a_bad_file_means_never_chosen()
    {
        var folder = Path.Combine(Path.GetTempPath(), "stv2-machine-page-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MachinePageChoiceStore(folder);
            Assert.Null(store.Load("a"));

            store.Save("a", "Counters");
            store.Save("b", "Inputs (X)");
            Assert.Equal("Counters", new MachinePageChoiceStore(folder).Load("a"));
            Assert.Equal("Inputs (X)", store.Load("b"));

            store.Save("a", MachinePageLayout.All);
            Assert.Equal(MachinePageLayout.All, store.Load("a"));

            File.WriteAllText(store.FilePath, "{ not json");
            Assert.Null(store.Load("b"));
            store.Save("b", "Counters");
            Assert.Equal("Counters", store.Load("b"));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}

public sealed class MachineProfileTemplateTests
{
    [Fact]
    public void The_template_imports_as_no_rows_and_its_examples_are_valid_rows_of_every_kind()
    {
        var path = Path.Combine(Path.GetTempPath(), "stv2-template-" + Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            MachineProfileExcel.WriteTemplate(path);

            var (items, problems) = MachineProfileExcel.Read(path);
            Assert.Empty(problems);
            Assert.Empty(items!);

            var examples = new MachineProfile { Name = "Examples", Items = [.. MachineProfileExcel.Examples] };
            Assert.Empty(examples.Problems());
            Assert.Equal(Enum.GetValues<MachineItemKind>().OrderBy(kind => kind), MachineProfileExcel.Examples.Select(item => item.Kind).Distinct().OrderBy(kind => kind));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public sealed class MachinePageEditTests
{
    private static MachineItem Row(string group, string name, MachineItemKind kind = MachineItemKind.Value, string address = "D1") =>
        new() { Group = group, Name = name, Kind = kind, Address = address };

    private static readonly MachineItem A1 = Row("A", "a1");
    private static readonly MachineItem A2 = Row("A", "a2", MachineItemKind.Button, "M1");
    private static readonly MachineItem A3 = Row("A", "a3");
    private static readonly MachineItem B1 = Row("B", "b1");
    private static readonly MachineItem C1 = Row("C", "c1");
    private static readonly IReadOnlyList<MachineItem> Rows = [A1, A2, A3, B1, C1];

    private static IEnumerable<string> Names(IEnumerable<MachineItem> rows) => rows.Select(row => row.Name);

    [Fact]
    public void Moving_up_and_down_skips_rows_shown_elsewhere_in_the_section()
    {
        // a2 is a button (shown on top), so a3 moves up past it to a1's place.
        Assert.Equal(["a3", "a2", "a1", "b1", "c1"], Names(MachinePageEdit.Move(Rows, A3, -1)));
        Assert.False(MachinePageEdit.CanMove(Rows, A1, -1));
        Assert.False(MachinePageEdit.CanMove(Rows, A2, +1));
        Assert.False(MachinePageEdit.CanMove(Rows, B1, +1));
    }

    [Fact]
    public void A_row_moved_to_another_tab_goes_to_its_end()
    {
        var moved = MachinePageEdit.MoveTo(Rows, A1, "B");

        Assert.Equal(["a2", "a3", "b1", "a1", "c1"], Names(moved));
        Assert.Equal("B", moved[3].Group);
        Assert.Equal("New", MachinePageEdit.MoveTo(Rows, C1, "New")[^1].Group);
    }

    [Fact]
    public void Tabs_are_renamed_moved_and_removed_with_their_rows()
    {
        Assert.Equal(["Z", "Z", "Z", "B", "C"], MachinePageEdit.RenameGroup(Rows, "A", "Z").Select(row => row.Group));
        Assert.Equal(["b1", "a1", "a2", "a3", "c1"], Names(MachinePageEdit.MoveGroup(Rows, "B", -1)));
        Assert.Equal(Names(Rows), Names(MachinePageEdit.MoveGroup(Rows, "A", -1)));
        Assert.Equal(["a1", "a2", "a3", "c1"], Names(MachinePageEdit.RemoveGroup(Rows, "B")));
    }

    [Fact]
    public void Rows_are_added_to_their_tab_duplicated_after_themselves_and_replaced_in_place()
    {
        Assert.Equal(["a1", "a2", "a3", "new", "b1", "c1"], Names(MachinePageEdit.Add(Rows, Row("A", "new"))));
        Assert.Equal(["a1", "a1 2", "a2", "a3", "b1", "c1"], Names(MachinePageEdit.Duplicate(Rows, A1, A1 with { Name = "a1 2" })));
        Assert.Equal(["a1", "x", "a3", "b1", "c1"], Names(MachinePageEdit.Replace(Rows, A2, A2 with { Name = "x" })));
        Assert.Equal(["a1", "a3", "b1", "c1"], Names(MachinePageEdit.Remove(Rows, A2)));
    }

    [Fact]
    public void Tab_names_must_be_new_and_unique_names_get_a_number()
    {
        Assert.NotNull(MachinePageEdit.GroupNameProblem(Rows, " "));
        Assert.NotNull(MachinePageEdit.GroupNameProblem(Rows, "b"));
        Assert.Null(MachinePageEdit.GroupNameProblem(Rows, "a", renaming: "A"));
        Assert.Null(MachinePageEdit.GroupNameProblem(Rows, "Setting 2"));
        Assert.Equal("x 3", MachinePageEdit.Unique("x", ["x", "X 2"]));
    }

    [Fact]
    public void Every_kind_has_a_place_in_its_section()
    {
        foreach (var kind in Enum.GetValues<MachineItemKind>())
        {
            Assert.InRange(MachinePageEdit.Place(kind), 0, 3);
        }
    }
}
