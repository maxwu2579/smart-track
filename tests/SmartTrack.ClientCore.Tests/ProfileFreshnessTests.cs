using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The limits on display and the saves of limits sent by this window:
///
/// - an answer that arrives late never replaces a newer confirmed version of the
///   same Product, and never one of another Product;
/// - selecting a Batch does not discard the limits that are being read.
///
/// (Saves of limits and what they block: <see cref="ProfileSaveGuardTests"/>.)
///
/// Delays are explicit: an answer is produced when the request arrives and is
/// delivered when the test releases it.
/// </summary>
public class ProfileFreshnessTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private sealed class World
    {
        public ConsoleBackend Backend { get; } = new();
        public Guid Factory { get; }
        public Guid A { get; }
        public Guid B { get; }
        public Guid Batch1 { get; }
        public Guid Batch2 { get; }

        public World()
        {
            Factory = Backend.AddFactory("F1");
            A = Backend.AddProduct(Factory, "A");
            B = Backend.AddProduct(Factory, "B", "80", 8);
            Batch1 = Backend.AddBatch(Factory, "X");
            Batch2 = Backend.AddBatch(Factory, "Y");
        }

        /// <summary>Product A (version 1: 50/12) and Batch X selected; the Batch locked. Not started.</summary>
        public async Task<FakeStation> ReadyAsync()
        {
            var station = FakeStation.Over(Backend);
            Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
            Assert.True((await station.Console.SelectProductAsync(A, None)).Ok);
            Assert.True(station.Console.SelectBatch(Batch1).Ok);
            Assert.True(station.Console.LockBatch().Ok);
            return station;
        }

        /// <summary>
        /// Holds the delivery of every answer to a matching request, in the order
        /// the requests arrive. Each answer was produced when its request arrived.
        /// </summary>
        public List<TaskCompletionSource> HoldAnswers(Func<SentRequest, bool> matches, int count)
        {
            var gates = Enumerable.Range(0, count).Select(_ => new TaskCompletionSource()).ToList();
            var next = -1;
            Backend.After = request =>
            {
                if (!matches(request))
                {
                    return Task.CompletedTask;
                }

                var index = Interlocked.Increment(ref next);
                return index < gates.Count ? gates[index].Task : Task.CompletedTask;
            };
            return gates;
        }
    }

    private static bool IsProfileRead(SentRequest request) =>
        request.Method == HttpMethod.Get && request.Path.EndsWith("/barcode-profile", StringComparison.Ordinal);

    private static Task Until(Func<bool> condition) =>
        Task.Run(() => Assert.True(SpinWait.SpinUntil(condition, 5000), "the awaited request did not arrive"));

    private static int ProfileReads(World world) => world.Backend.Requests.Count(IsProfileRead);

    private static (int Version, decimal Score, int Count) Shown(FakeStation station) =>
        (station.Console.Profile!.VersionNumber, station.Console.Profile.MinCameraScore, station.Console.Profile.ExpectedCameraCount);

    // --- P2-A: a late answer never replaces a newer version ---------------------------

    [Fact]
    public async Task Late_version_1_answer_does_not_replace_version_2_that_is_on_display()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        var gates = world.HoldAnswers(IsProfileRead, 1);

        // The first reading is answered with version 1 and that answer is delayed.
        var slow = station.Console.RefreshProfileAsync(None);
        world.Backend.AddVersion(world.A, "70", 10);
        var fast = await station.Console.RefreshProfileAsync(None);
        var beforeTheLateAnswer = Shown(station);
        gates[0].SetResult();
        var late = await slow;

        Assert.True(fast.Ok);
        Assert.Equal((2, 70m, 10), beforeTheLateAnswer);
        // Still version 2, with its own score and count: the three values belong together.
        Assert.Equal((2, 70m, 10), Shown(station));
        Assert.Equal(ProfileState.Loaded, station.Console.ProfileState);
        Assert.True(late.Ok);
    }

    [Fact]
    public async Task Late_answer_to_starts_own_reading_does_not_replace_the_newer_version()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        var gates = world.HoldAnswers(IsProfileRead, 1);

        var readsBefore = ProfileReads(world);
        var starting = station.Console.StartAsync(None);
        // Start's reading was answered with version 1; meanwhile version 2 is saved and displayed.
        await Until(() => ProfileReads(world) > readsBefore);
        world.Backend.AddVersion(world.A, "70", 12);
        await station.Console.RefreshProfileAsync(None);
        gates[0].SetResult();
        var started = await starting;
        var scan = station.Console.Emit("PASS-1", 90m, 12)!;
        var result = await station.Console.ProcessAsync(scan, None);

        Assert.True(started.Ok);
        Assert.Equal((2, 70m, 12), Shown(station));
        // The display agreed with what the backend applied, so there is nothing to report.
        Assert.Equal(2, scan.DisplayedProfile.VersionNumber);
        Assert.Null(result.LimitsNotice);
    }

    [Fact]
    public async Task Late_failure_of_an_earlier_reading_does_not_hide_the_limits_read_since()
    {
        var world = new World();
        var station = FakeStation.Over(world.Backend, retries: 0);
        await station.Console.LoadFactoriesAsync(None);
        Assert.True((await station.Console.SelectProductAsync(world.A, None)).Ok);
        var release = new TaskCompletionSource();
        var armed = 1;
        world.Backend.Before = async request =>
        {
            if (IsProfileRead(request) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                await release.Task;
                throw new HttpRequestException("synthetic: the earlier reading failed late");
            }
        };

        var readsBefore = ProfileReads(world);
        var failing = station.Console.RefreshProfileAsync(None);
        await Until(() => ProfileReads(world) > readsBefore);
        world.Backend.AddVersion(world.A, "70", 12);
        var fresh = await station.Console.RefreshProfileAsync(None);
        release.SetResult();
        await failing;

        Assert.True(fresh.Ok);
        Assert.Equal(ProfileState.Loaded, station.Console.ProfileState);
        Assert.Equal((2, 70m, 12), Shown(station));
    }

    [Fact]
    public async Task Late_answer_for_product_a_is_ignored_after_switching_to_b_whatever_its_version()
    {
        var world = new World();
        // A has three versions, B has one: version numbers of different Products are not compared.
        world.Backend.AddVersion(world.A, "60", 12);
        world.Backend.AddVersion(world.A, "70", 12);
        var station = FakeStation.Over(world.Backend);
        await station.Console.LoadFactoriesAsync(None);
        var gates = world.HoldAnswers(request => request.Path.Contains($"{world.A}/barcode-profile"), 1);

        var slow = station.Console.SelectProductAsync(world.A, None);
        var fast = await station.Console.SelectProductAsync(world.B, None);
        gates[0].SetResult();
        var late = await slow;
        // And back to A: its version 3 is shown although B's version 1 was on display.
        var back = await station.Console.SelectProductAsync(world.A, None);

        Assert.True(fast.Ok);
        Assert.False(late.Ok);
        Assert.True(back.Ok);
        Assert.Equal((world.A, 3, 70m), (station.Console.Profile!.ProductId, station.Console.Profile.VersionNumber, station.Console.Profile.MinCameraScore));
    }

    [Theory]
    [InlineData(2, 0, 1)]
    [InlineData(0, 2, 1)]
    [InlineData(1, 0, 2)]
    [InlineData(2, 1, 0)]
    public async Task Readings_answered_out_of_order_end_on_the_newest_version_and_never_stay_loading(
        int first, int second, int third)
    {
        var world = new World();
        var station = await world.ReadyAsync();
        var gates = world.HoldAnswers(IsProfileRead, 3);

        // Three readings; the backend had version 1, 2 and 3 when each one arrived.
        var sent = ProfileReads(world);
        var readings = new List<Task<ConsoleResult>> { station.Console.RefreshProfileAsync(None) };
        await Until(() => ProfileReads(world) == sent + 1);
        world.Backend.AddVersion(world.A, "60", 12);
        readings.Add(station.Console.RefreshProfileAsync(None));
        await Until(() => ProfileReads(world) == sent + 2);
        world.Backend.AddVersion(world.A, "70", 12);
        readings.Add(station.Console.RefreshProfileAsync(None));
        await Until(() => ProfileReads(world) == sent + 3);
        var highest = 1;
        foreach (var index in new[] { first, second, third })
        {
            gates[index].SetResult();
            await readings[index];
            // Whatever has arrived so far, the display never goes back and never hangs.
            Assert.Equal(ProfileState.Loaded, station.Console.ProfileState);
            Assert.True(station.Console.Profile!.VersionNumber >= highest);
            highest = station.Console.Profile.VersionNumber;
        }

        Assert.Equal((3, 70m, 12), Shown(station));
    }

    // --- P2-B: a Batch selection does not cancel the limits ------------------------------

    [Fact]
    public async Task Batch_selected_while_the_limits_are_read_does_not_discard_them()
    {
        var world = new World();
        var station = FakeStation.Over(world.Backend);
        await station.Console.LoadFactoriesAsync(None);
        var gates = world.HoldAnswers(IsProfileRead, 1);

        var selecting = station.Console.SelectProductAsync(world.A, None);
        var whileReading = station.Console.ProfileState;
        var batch = station.Console.SelectBatch(world.Batch1);
        var otherBatch = station.Console.SelectBatch(world.Batch2);
        gates[0].SetResult();
        var selected = await selecting;

        Assert.Equal(ProfileState.Loading, whileReading);
        Assert.True(batch.Ok && otherBatch.Ok);
        Assert.True(selected.Ok, selected.Message);
        Assert.Equal((ProfileState.Loaded, world.Batch2), (station.Console.ProfileState, station.Console.Batch!.Id));
        Assert.Equal((1, 50m, 12), Shown(station));
        station.Console.LockBatch();
        Assert.Null(station.Console.StartBlocker);
    }

    [Fact]
    public async Task Product_or_factory_change_still_discards_the_answer_of_the_earlier_selection()
    {
        var world = new World();
        var other = world.Backend.AddFactory("F2");
        world.Backend.AddProduct(other, "Q");
        var station = FakeStation.Over(world.Backend);
        await station.Console.LoadFactoriesAsync(None);
        await station.Console.SelectFactoryAsync(world.Factory, None);
        var gates = world.HoldAnswers(IsProfileRead, 1);

        var slow = station.Console.SelectProductAsync(world.A, None);
        var factory = await station.Console.SelectFactoryAsync(other, None);
        gates[0].SetResult();
        var late = await slow;

        Assert.True(factory.Ok);
        Assert.False(late.Ok);
        // No limits of a Product of the earlier Factory, and nothing left "reading".
        Assert.Equal(ProfileState.None, station.Console.ProfileState);
        Assert.Null(station.Console.Profile);
        Assert.Null(station.Console.Product);
    }

    [Fact]
    public async Task Failed_reading_is_a_clear_state_and_refresh_recovers_it()
    {
        var world = new World();
        var station = FakeStation.Over(world.Backend);
        await station.Console.LoadFactoriesAsync(None);
        world.Backend.Offline = true;

        var selected = await station.Console.SelectProductAsync(world.A, None);
        var failedState = (station.Console.ProfileState, station.Console.Profile, station.Console.ProfileMessage);
        world.Backend.Offline = false;
        var refreshed = await station.Console.RefreshProfileAsync(None);

        Assert.False(selected.Ok);
        Assert.Equal(ProfileState.Unknown, failedState.ProfileState);
        Assert.Null(failedState.Profile);
        Assert.Contains("could not be read", failedState.ProfileMessage);
        Assert.Contains("Refresh beside Limits", failedState.ProfileMessage);
        Assert.True(refreshed.Ok);
        Assert.Equal((ProfileState.Loaded, 1), (station.Console.ProfileState, station.Console.Profile!.VersionNumber));
    }
}
