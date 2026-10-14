using System.Reflection;
using System.Text.Json;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Start protection around a save of Product limits (owner decision, and the
/// three P1 findings of its review):
///
/// - an unknown outcome is never lifted by the operator, by a check, or by what
///   the version history shows;
/// - the record of unsettled saves is on disk before the request is sent and
///   survives a restart;
/// - a record that cannot be written stops the request, and one that cannot be
///   read blocks everything.
///
/// Stub backend, real files. Every station has its own state folder; a
/// "restart" is a new station over the folder of the earlier one.
/// </summary>
public class ProfileSaveGuardTests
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
        public async Task<FakeStation> ReadyAsync(string? stateDirectory = null)
        {
            var station = FakeStation.Over(Backend, stateDirectory: stateDirectory);
            Assert.True((await station.Console.LoadFactoriesAsync(None)).Ok);
            await station.Console.SelectProductAsync(A, None);
            Assert.True(station.Console.SelectBatch(Batch1).Ok);
            Assert.True(station.Console.LockBatch().Ok);
            return station;
        }

        /// <summary>
        /// The application is started again: the earlier client ends (its ownership
        /// of the state folder is released), then new objects over the same folder.
        /// </summary>
        public Task<FakeStation> RestartAsync(FakeStation earlier)
        {
            earlier.Exit();
            return ReadyAsync(earlier.StateDirectory);
        }

        /// <summary>Makes the next save of limits end without an answer; the request never arrives.</summary>
        public void LoseTheSaveRequest() => Backend.Before = request => IsProfileSave(request)
            ? throw new HttpRequestException("synthetic: no answer")
            : Task.CompletedTask;

        /// <summary>The next save of limits is stored by the backend; its answer is lost.</summary>
        public void LoseTheSaveAnswer() => Backend.After = request => IsProfileSave(request)
            ? throw new HttpRequestException("synthetic: answer lost")
            : Task.CompletedTask;

        public void Deliver() => (Backend.Before, Backend.After) = (null, null);
    }

    private static bool IsProfileSave(SentRequest request) =>
        request.Method == HttpMethod.Post && request.Path.EndsWith("/barcode-profile-versions", StringComparison.Ordinal);

    private static bool IsProfileRead(SentRequest request) =>
        request.Method == HttpMethod.Get && request.Path.EndsWith("/barcode-profile", StringComparison.Ordinal);

    private static Task Until(Func<bool> condition) =>
        Task.Run(() => Assert.True(SpinWait.SpinUntil(condition, 5000), "the awaited request did not arrive"));

    private static string Record(FakeStation station) => File.ReadAllText(station.SaveGuard.FilePath);

    private static int StoredSaves(FakeStation station) =>
        JsonDocument.Parse(Record(station)).RootElement.GetProperty("Saves").GetArrayLength();

    // --- in flight ----------------------------------------------------------------------

    [Fact]
    public async Task Save_is_on_disk_before_it_is_sent_and_blocks_start_while_it_is_in_flight()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        var release = new TaskCompletionSource();
        string? recordWhenTheRequestArrived = null;
        world.Backend.Before = request =>
        {
            if (!IsProfileSave(request))
            {
                return Task.CompletedTask;
            }

            // What a restart at this very moment would find.
            recordWhenTheRequestArrived = Record(station);
            return release.Task;
        };

        var saving = station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        await Until(() => world.Backend.Requests.Any(IsProfileSave));
        var inFlight = station.SaveGuard.For(world.A);
        var blocker = station.Console.StartBlocker;
        var requestsBefore = world.Backend.Requests.Count;
        var started = await station.Console.StartAsync(None);
        var second = await station.Editor.SaveLimitsAsync(world.A, "80", "12", None);
        var requestsAfter = world.Backend.Requests.Count;
        release.SetResult();
        var saved = await saving;

        Assert.NotNull(recordWhenTheRequestArrived);
        Assert.Contains(world.A.ToString(), recordWhenTheRequestArrived);
        Assert.Contains("\"InFlight\"", recordWhenTheRequestArrived);
        Assert.True(inFlight is { State: ProfileSaveState.InFlight, MinimumScore: 70m, ExpectedCount: 12, BaselineVersion: 1 });
        Assert.Equal("Profile save in progress. Wait for confirmation before starting.", blocker);
        Assert.False(started.Ok);
        Assert.Contains("Profile save in progress", started.Message);
        Assert.Null(station.Console.Emit("SYN-1", 90m, 12));
        // The refused Start asked the backend nothing, and the second save was not sent.
        Assert.False(second.Ok);
        Assert.Equal(requestsBefore, requestsAfter);
        Assert.Single(world.Backend.Requests, IsProfileSave);
        Assert.True(saved.Ok, saved.Message);
        Assert.Equal(0, StoredSaves(station));
    }

    [Fact]
    public async Task Confirmed_save_allows_start_only_after_the_profile_was_read_back()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        var release = new TaskCompletionSource();
        var armed = 1;
        // The save is stored and answered at once; the reading that follows it is delayed.
        world.Backend.After = request =>
            IsProfileRead(request) && Interlocked.Exchange(ref armed, 0) == 1 ? release.Task : Task.CompletedTask;

        var saving = station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        await Until(() => station.SaveGuard.For(world.A) is { State: ProfileSaveState.RefreshRequired });
        var blocker = station.Console.StartBlocker;
        var refused = await station.Console.StartAsync(None);
        release.SetResult();
        var saved = await saving;
        var started = await station.Console.StartAsync(None);
        var scan = station.Console.Emit("PASS-1", 90m, 12)!;
        var result = await station.Console.ProcessAsync(scan, None);

        Assert.Contains("saved as version 2, but the profile has not been read back", blocker);
        Assert.False(refused.Ok);
        Assert.True(saved.Ok, saved.Message);
        Assert.Contains("Saved as version 2", saved.Message);
        Assert.Null(station.SaveGuard.For(world.A));
        Assert.True(started.Ok, started.Message);
        Assert.Equal((2, 70m, 12), (station.Console.Profile!.VersionNumber, station.Console.Profile.MinCameraScore, station.Console.Profile.ExpectedCameraCount));
        Assert.Equal((ScanStatus.Pass, null), (result.Outcome.Status, result.LimitsNotice));
    }

    [Fact]
    public async Task Confirmed_save_whose_read_back_fails_stays_blocking_across_a_restart_until_it_succeeds()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        world.Backend.Before = request => IsProfileRead(request)
            ? throw new HttpRequestException("synthetic: not reachable")
            : Task.CompletedTask;

        var saved = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        var started = await station.Console.StartAsync(None);
        world.Deliver();
        var restarted = await world.RestartAsync(station);
        var afterRestart = restarted.SaveGuard.For(world.A);
        var blockedAfterRestart = await restarted.Console.StartAsync(None);
        var readBack = await restarted.Editor.ReadBackendProfileAsync(world.A, None);
        var startedAfterReadBack = await restarted.Console.StartAsync(None);

        // Stored, and said so; but not read back, so Start is not available.
        Assert.False(saved.Ok);
        Assert.Contains("Saved as version 2", saved.Message);
        Assert.Contains("could not be read back", saved.Message);
        Assert.False(started.Ok);
        Assert.True(afterRestart is { State: ProfileSaveState.RefreshRequired, ConfirmedVersion: 2 });
        Assert.False(blockedAfterRestart.Ok);
        Assert.True(readBack.Ok, readBack.Message);
        Assert.Null(restarted.SaveGuard.For(world.A));
        Assert.True(startedAfterReadBack.Ok, startedAfterReadBack.Message);
        Assert.Equal(2, restarted.Console.Profile!.VersionNumber);
        Assert.Single(world.Backend.Requests, IsProfileSave);
    }

    // --- unknown outcome (P1-A, P1-B) -------------------------------------------------------

    [Fact]
    public async Task Unknown_outcome_cannot_be_lifted_by_a_check_or_by_the_operator()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        world.LoseTheSaveRequest();

        var saved = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        world.Deliver();
        var unknown = station.SaveGuard.For(world.A);
        var blocker = station.Console.StartBlocker;
        var started = await station.Console.StartAsync(None);
        var again = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        var writesBeforeTheChecks = world.Backend.Writes.Count;
        var check = await station.Editor.ReadBackendProfileAsync(world.A, None);
        var checkAgain = await station.Editor.ReadBackendProfileAsync(world.A, None);
        var startedAfterChecks = await station.Console.StartAsync(None);

        Assert.False(saved.Ok);
        Assert.Contains("NOT KNOWN whether the limits", saved.Message);
        Assert.Contains("it was not sent a second time", saved.Message);
        Assert.True(unknown is { State: ProfileSaveState.Unknown });
        Assert.Contains("is unknown and cannot be established from this client", blocker);
        Assert.False(started.Ok);
        // No second POST: not by the client, not through a second save by the operator.
        Assert.False(again.Ok);
        Assert.Contains("No further save is sent", again.Message);
        Assert.Single(world.Backend.Requests, IsProfileSave);
        // The check reads and informs. It settles nothing and says so.
        Assert.False(check.Ok);
        Assert.Contains("INFORMATION ONLY", check.Message);
        Assert.Contains("The outcome stays UNKNOWN and Start stays blocked", check.Message);
        Assert.False(checkAgain.Ok);
        Assert.Equal(writesBeforeTheChecks, world.Backend.Writes.Count);
        Assert.True(station.SaveGuard.For(world.A) is { State: ProfileSaveState.Unknown });
        Assert.False(startedAfterChecks.Ok);
        Assert.False(station.Console.IsRunning);
        Assert.Equal(1, world.Backend.VersionCount(world.A));
    }

    [Fact]
    public void Nothing_public_can_accept_override_or_clear_an_unsettled_save()
    {
        // The only way out of the record is the backend's own answer to the request,
        // handled inside ClientCore. No operator-facing call exists for it.
        string[] forbidden = ["Accept", "Acknowledge", "Override", "Unblock", "Clear", "Resolve", "Settle", "Force", "Dismiss"];
        var callable = new[] { typeof(ProfileSaveGuard), typeof(ConfigurationEditor), typeof(ProductionConsole) }
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Select(method => method.Name)
            .ToList();

        Assert.NotEmpty(callable);
        Assert.DoesNotContain(callable, name => forbidden.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)));
        // What the editor offers for an unsettled save is a reading, and nothing else.
        Assert.Contains("ReadBackendProfileAsync", callable);
    }

    [Fact]
    public async Task Identical_limits_saved_by_another_client_do_not_resolve_an_unknown_save()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        world.LoseTheSaveRequest();
        await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        world.Deliver();
        // Someone else saves exactly the same limits: a newer version with the same values exists.
        world.Backend.AddVersion(world.A, "70", 12);

        var check = await station.Editor.ReadBackendProfileAsync(world.A, None);
        var started = await station.Console.StartAsync(None);

        Assert.False(check.Ok);
        Assert.Contains("the backend's newest profile is version 2 (Minimum Score 70, Expected Count 12)", check.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("does not show whether that save was stored", check.Message);
        Assert.DoesNotContain("the save is stored", check.Message);
        Assert.True(station.SaveGuard.For(world.A) is { State: ProfileSaveState.Unknown });
        Assert.False(started.Ok);
        Assert.Equal(1, StoredSaves(station));
    }

    [Fact]
    public async Task Lost_answer_to_a_stored_save_is_not_retried_and_stays_unknown()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        world.LoseTheSaveAnswer();

        var saved = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        world.Deliver();
        var check = await station.Editor.ReadBackendProfileAsync(world.A, None);
        var started = await station.Console.StartAsync(None);

        // The backend did store it; this client was never told, and cannot tell it
        // apart from someone else's identical save. So it does not claim it.
        Assert.Equal(2, world.Backend.VersionCount(world.A));
        Assert.False(saved.Ok);
        Assert.Single(world.Backend.Requests, IsProfileSave);
        Assert.False(check.Ok);
        Assert.True(station.SaveGuard.For(world.A) is { State: ProfileSaveState.Unknown });
        Assert.False(started.Ok);
    }

    [Fact]
    public async Task Answer_that_does_not_fit_the_request_is_unknown_not_confirmed()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        // The answer to the save carries other limits than the ones that were sent.
        var handler = new RewritingHandler(world.Backend, body => body.Replace("\"70\"", "\"71\"", StringComparison.Ordinal));
        var tampered = FakeStation.Over(handler);
        await tampered.Console.LoadFactoriesAsync(None);
        await tampered.Console.SelectProductAsync(world.A, None);

        var saved = await tampered.Editor.SaveLimitsAsync(world.A, "70", "12", None);

        Assert.False(saved.Ok);
        Assert.Contains("NOT KNOWN", saved.Message);
        Assert.True(tampered.SaveGuard.For(world.A) is { State: ProfileSaveState.Unknown });
    }

    // --- restart (P1-C) -----------------------------------------------------------------------

    [Fact]
    public async Task Restart_after_an_unknown_outcome_still_blocks_that_product()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        world.LoseTheSaveAnswer();
        await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        world.Deliver();

        var restarted = await world.RestartAsync(station);
        var restored = restarted.SaveGuard.For(world.A);
        var blocker = restarted.Console.StartBlocker;
        var started = await restarted.Console.StartAsync(None);
        var save = await restarted.Editor.SaveLimitsAsync(world.A, "75", "12", None);
        var check = await restarted.Editor.ReadBackendProfileAsync(world.A, None);
        var restartedAgain = await world.RestartAsync(restarted);

        Assert.True(restored is { State: ProfileSaveState.Unknown, MinimumScore: 70m, ExpectedCount: 12 });
        Assert.Equal(station.SaveGuard.For(world.A)!.OperationId, restored.OperationId);
        Assert.Contains("is unknown and cannot be established", blocker);
        Assert.False(started.Ok);
        Assert.False(save.Ok);
        Assert.False(check.Ok);
        Assert.Single(world.Backend.Requests, IsProfileSave);
        // The production session is not restored: only the safety record is.
        Assert.False(restarted.Console.IsRunning);
        Assert.Equal(0, restarted.Console.Session);
        Assert.False((await restartedAgain.Console.StartAsync(None)).Ok);
    }

    [Fact]
    public async Task Restart_while_a_save_is_in_flight_fails_closed()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        var never = new TaskCompletionSource();
        world.Backend.Before = request => IsProfileSave(request) ? never.Task : Task.CompletedTask;

        var saving = station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        await Until(() => world.Backend.Requests.Any(IsProfileSave));
        // The application stops here. Its answer, if any, is never seen.
        world.Backend.Before = null;
        var restarted = await world.RestartAsync(station);
        var restored = restarted.SaveGuard.For(world.A);
        var started = await restarted.Console.StartAsync(None);
        var save = await restarted.Editor.SaveLimitsAsync(world.A, "70", "12", None);

        Assert.True(restored is { State: ProfileSaveState.Unknown });
        Assert.False(started.Ok);
        Assert.Contains("is unknown", started.Message);
        Assert.False(save.Ok);
        Assert.Single(world.Backend.Requests, IsProfileSave);
        never.SetException(new HttpRequestException("synthetic: the old process is gone"));
        await saving;
    }

    [Fact]
    public async Task Restart_restores_no_session_and_blocks_only_the_product_with_the_unsettled_save()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        world.LoseTheSaveRequest();
        await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        world.Deliver();

        station.Exit();
        var restarted = FakeStation.Over(world.Backend, stateDirectory: station.StateDirectory);
        var atStart = (restarted.Console.IsRunning, restarted.Console.IsBatchLocked, restarted.Console.Product, restarted.Console.Batch);
        await restarted.Console.LoadFactoriesAsync(None);
        await restarted.Console.SelectProductAsync(world.B, None);
        restarted.Console.SelectBatch(world.Batch1);
        restarted.Console.LockBatch();
        var blockerForB = restarted.Console.StartBlocker;
        var startedB = await restarted.Console.StartAsync(None);
        // Switching back to A, and changing the Batch, does not get around it.
        restarted.Console.Stop();
        await restarted.Console.SelectProductAsync(world.A, None);
        var blockedA = await restarted.Console.StartAsync(None);
        restarted.Console.UnlockBatch(confirmed: true);
        restarted.Console.SelectBatch(world.Batch2);
        restarted.Console.LockBatch();
        var blockedAOtherBatch = await restarted.Console.StartAsync(None);

        Assert.Equal((false, false, null, null), atStart);
        Assert.Null(blockerForB);
        Assert.True(startedB.Ok, startedB.Message);
        Assert.False(blockedA.Ok);
        Assert.False(blockedAOtherBatch.Ok);
        Assert.Contains("is unknown", blockedAOtherBatch.Message);
    }

    // --- refusal --------------------------------------------------------------------------------

    [Fact]
    public async Task Refused_save_leaves_nothing_behind_now_or_after_a_restart()
    {
        var world = new World();
        var station = await world.ReadyAsync();

        var refused = await station.Editor.SaveLimitsAsync(world.A, "70", "0", None);
        var restarted = await world.RestartAsync(station);
        var started = await restarted.Console.StartAsync(None);

        Assert.False(refused.Ok);
        Assert.Contains("was not created", refused.Message);
        Assert.Contains("expected_camera_count", refused.Message);
        Assert.Null(station.SaveGuard.For(world.A));
        Assert.Null(station.Console.StartBlocker);
        Assert.Equal(0, StoredSaves(station));
        Assert.Null(restarted.SaveGuard.For(world.A));
        Assert.True(started.Ok, started.Message);
        Assert.Equal(1, restarted.Console.Profile!.VersionNumber);
    }

    // --- the record itself ------------------------------------------------------------------------

    [Fact]
    public async Task Second_client_over_the_same_state_folder_is_refused_while_the_first_runs()
    {
        var world = new World();
        var station = await world.ReadyAsync();

        var refused = Assert.Throws<StateDirectoryUnavailableException>(
            () => FakeStation.Over(world.Backend, stateDirectory: station.StateDirectory));
        station.Exit();
        var restarted = FakeStation.Over(world.Backend, stateDirectory: station.StateDirectory);

        Assert.Contains("already running with the same state folder", refused.Message);
        Assert.Null(restarted.SaveGuard.Fault);
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("")]
    [InlineData("""{"Format":2,"Saves":[]}""")]
    [InlineData("""{"Format":1}""")]
    [InlineData("""{"Format":1,"Saves":[null]}""")]
    [InlineData("""{"Format":1,"Saves":[{"OperationId":"11111111-1111-4111-8111-111111111111","ProductId":"22222222-2222-4222-8222-222222222222","State":"Settled"}]}""")]
    [InlineData("""{"Format":1,"Saves":[{"OperationId":"11111111-1111-4111-8111-111111111111","ProductId":"00000000-0000-0000-0000-000000000000","State":"Unknown"}]}""")]
    public async Task Unreadable_record_blocks_every_product_and_is_not_overwritten(string content)
    {
        var world = new World();
        var directory = FakeStation.NewStateDirectory();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ProfileSaveGuard.FileName);
        await File.WriteAllTextAsync(path, content);

        var station = await world.ReadyAsync(directory);
        var blockerA = station.Console.StartBlocker;
        var startedA = await station.Console.StartAsync(None);
        await station.Console.SelectProductAsync(world.B, None);
        var startedB = await station.Console.StartAsync(None);
        var saved = await station.Editor.SaveLimitsAsync(world.B, "85", "8", None);

        Assert.NotNull(station.SaveGuard.Fault);
        Assert.Contains("cannot be read", blockerA);
        Assert.False(startedA.Ok);
        Assert.False(startedB.Ok);
        Assert.False(saved.Ok);
        Assert.DoesNotContain(world.Backend.Requests, IsProfileSave);
        // Unreadable is not treated as empty, and the evidence is left as it was.
        Assert.Equal(content, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Record_holds_configuration_only_is_replaced_whole_and_an_empty_one_blocks_nothing()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        world.LoseTheSaveRequest();
        await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        world.Deliver();

        var entry = JsonDocument.Parse(Record(station)).RootElement.GetProperty("Saves")[0];
        var files = Directory.GetFiles(station.StateDirectory).Select(Path.GetFileName).ToList();
        var emptyDirectory = FakeStation.NewStateDirectory();
        Directory.CreateDirectory(emptyDirectory);
        await File.WriteAllTextAsync(Path.Combine(emptyDirectory, ProfileSaveGuard.FileName), """{"Format":1,"Saves":[]}""");
        var empty = await world.ReadyAsync(emptyDirectory);

        Assert.Equal(
            ["BaselineVersion", "ConfirmedVersion", "ExpectedCount", "MinimumScore", "OperationId", "ProductCode", "ProductId", "StartedAt", "State"],
            entry.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.Equal((world.A, "A", "Unknown"), (entry.GetProperty("ProductId").GetGuid(), entry.GetProperty("ProductCode").GetString(), entry.GetProperty("State").GetString()));
        // One file, no half-written leftovers.
        Assert.Equal([ProfileSaveGuard.FileName], files);
        Assert.Null(empty.SaveGuard.Fault);
        Assert.Null(empty.Console.StartBlocker);
    }

    // --- scope of the guard -------------------------------------------------------------------------

    [Fact]
    public async Task Save_for_another_product_does_not_block_the_selected_one()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        var release = new TaskCompletionSource();
        world.Backend.Before = request => IsProfileSave(request) ? release.Task : Task.CompletedTask;

        var saving = station.Editor.SaveLimitsAsync(world.B, "85", "8", None);
        await Until(() => world.Backend.Requests.Any(IsProfileSave));
        var blocker = station.Console.StartBlocker;
        var started = await station.Console.StartAsync(None);
        release.SetResult();
        var saved = await saving;

        // Per Product: a save for B cannot change A's limits.
        Assert.Null(blocker);
        Assert.True(started.Ok);
        Assert.Equal((world.A, 1), (station.Console.Profile!.ProductId, station.Console.Profile.VersionNumber));
        Assert.True(saved.Ok, saved.Message);
        Assert.Equal(2, world.Backend.VersionCount(world.B));
        Assert.Null(station.SaveGuard.For(world.B));
    }

    [Fact]
    public async Task Save_is_refused_while_start_is_in_progress_and_while_running()
    {
        var world = new World();
        var station = await world.ReadyAsync();
        var release = new TaskCompletionSource();
        world.Backend.Before = request => request.Method == HttpMethod.Put ? release.Task : Task.CompletedTask;

        var starting = station.Console.StartAsync(None);
        await Until(() => world.Backend.Requests.Any(request => request.Method == HttpMethod.Put));
        var duringStart = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        release.SetResult();
        var started = await starting;
        var whileRunning = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);

        Assert.True(started.Ok);
        Assert.False(duringStart.Ok || whileRunning.Ok);
        Assert.DoesNotContain(world.Backend.Requests, IsProfileSave);
        Assert.Null(station.SaveGuard.For(world.A));
        Assert.False(File.Exists(station.SaveGuard.FilePath));
    }

    /// <summary>Passes requests to the stub backend and alters the body of the answer to a save.</summary>
    private sealed class RewritingHandler(ConsoleBackend backend, Func<string, string> rewrite) : DelegatingHandler(backend)
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method != HttpMethod.Post
                || !request.RequestUri!.AbsolutePath.EndsWith("/barcode-profile-versions", StringComparison.Ordinal))
            {
                return response;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return BackendJson.Response(response.StatusCode, rewrite(body));
        }
    }
}
