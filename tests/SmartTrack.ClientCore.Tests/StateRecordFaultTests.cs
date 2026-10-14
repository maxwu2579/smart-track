using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The safety record of unsettled saves when the file system misbehaves, and
/// the ownership of the state folder inside one process. "No record" is accepted
/// only from an open that reports the file absent in a folder that exists and can
/// be read; everything else blocks. Faults are put in through
/// <see cref="IStateFileSystem"/>, and the ones Windows can produce on demand
/// (a denied read, a locked file, an unreadable folder) are also produced for real.
/// </summary>
public class StateRecordFaultTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>The real file system, with one chosen fault.</summary>
    private sealed class FaultyFiles : IStateFileSystem
    {
        public Exception? OnCreateDirectory { get; set; }
        public Exception? OnVerifyDirectory { get; set; }
        public Exception? OnOpenRead { get; set; }
        public Exception? OnCreateNew { get; set; }
        public Exception? OnReplace { get; set; }
        public int CreateNewCalls { get; private set; }

        public void CreateDirectory(string directory) => Throw(OnCreateDirectory, () => StateFileSystem.Instance.CreateDirectory(directory));

        public void VerifyDirectory(string directory) => Throw(OnVerifyDirectory, () => StateFileSystem.Instance.VerifyDirectory(directory));

        public Stream OpenRead(string path) => OnOpenRead is { } fault ? throw fault : StateFileSystem.Instance.OpenRead(path);

        public Stream CreateNew(string path)
        {
            CreateNewCalls++;
            return OnCreateNew is { } fault ? throw fault : StateFileSystem.Instance.CreateNew(path);
        }

        public void Replace(string source, string destination) => Throw(OnReplace, () => StateFileSystem.Instance.Replace(source, destination));

        public void Delete(string path) => StateFileSystem.Instance.Delete(path);

        private static void Throw(Exception? fault, Action otherwise)
        {
            if (fault is not null)
            {
                throw fault;
            }

            otherwise();
        }
    }

    private sealed class World
    {
        public ConsoleBackend Backend { get; } = new();
        public Guid A { get; }
        public Guid B { get; }

        public World()
        {
            var factory = Backend.AddFactory("F1");
            A = Backend.AddProduct(factory, "A");
            B = Backend.AddProduct(factory, "B", "80", 8);
            Backend.AddBatch(factory, "X");
        }

        public async Task<FakeStation> ReadyAsync(string? directory = null, IStateFileSystem? files = null)
        {
            var station = FakeStation.Over(Backend, stateDirectory: directory, files: files);
            await station.Console.LoadFactoriesAsync(None);
            await station.Console.SelectProductAsync(A, None);
            station.Console.SelectBatch(station.Console.Batches[0].Id);
            station.Console.LockBatch();
            return station;
        }
    }

    private static bool IsProfileSave(SentRequest request) =>
        request.Method == HttpMethod.Post && request.Path.EndsWith("/barcode-profile-versions", StringComparison.Ordinal);

    /// <summary>Start refused for every Product, no save sent, and the fault named.</summary>
    private static async Task AssertBlockedEverywhere(World world, FakeStation station)
    {
        Assert.NotNull(station.SaveGuard.Fault);
        Assert.Contains("cannot be read", station.SaveGuard.Fault);
        Assert.False((await station.Console.StartAsync(None)).Ok);
        await station.Console.SelectProductAsync(world.B, None);
        Assert.False((await station.Console.StartAsync(None)).Ok);
        var saved = await station.Editor.SaveLimitsAsync(world.B, "85", "8", None);
        Assert.False(saved.Ok);
        Assert.DoesNotContain(world.Backend.Requests, IsProfileSave);
    }

    // --- injected faults -----------------------------------------------------------------

    public static TheoryData<string, Exception> OpenFaults => new()
    {
        { "denied read", new UnauthorizedAccessException("synthetic") },
        { "folder not found at the open", new DirectoryNotFoundException("synthetic") },
        { "sharing violation", new IOException("synthetic") },
        { "path too long", new PathTooLongException("synthetic") },
    };

    [Theory]
    [MemberData(nameof(OpenFaults))]
    public async Task Record_that_cannot_be_opened_is_a_fault_never_an_empty_record(string kind, Exception fault)
    {
        var world = new World();
        var station = await world.ReadyAsync(files: new FaultyFiles { OnOpenRead = fault });

        Assert.False(string.IsNullOrEmpty(kind));
        Assert.Contains(fault.GetType().Name, station.SaveGuard.Fault);
        await AssertBlockedEverywhere(world, station);
    }

    [Fact]
    public async Task Folder_that_cannot_be_listed_is_a_fault()
    {
        var world = new World();
        var station = await world.ReadyAsync(files: new FaultyFiles { OnVerifyDirectory = new UnauthorizedAccessException("synthetic") });

        await AssertBlockedEverywhere(world, station);
    }

    [Fact]
    public async Task Folder_that_cannot_be_created_is_a_fault()
    {
        var world = new World();
        var station = await world.ReadyAsync(files: new FaultyFiles { OnCreateDirectory = new IOException("synthetic") });

        await AssertBlockedEverywhere(world, station);
    }

    [Fact]
    public async Task Absent_record_in_a_usable_folder_is_a_clean_first_run()
    {
        var world = new World();
        var files = new FaultyFiles();
        var station = await world.ReadyAsync(files: files);

        var started = await station.Console.StartAsync(None);

        Assert.Null(station.SaveGuard.Fault);
        Assert.Empty(station.SaveGuard.All);
        Assert.True(started.Ok, started.Message);
        Assert.True(Directory.Exists(station.StateDirectory));
        Assert.False(File.Exists(station.SaveGuard.FilePath));
    }

    [Fact]
    public async Task Save_is_not_sent_when_the_record_cannot_be_written()
    {
        var world = new World();
        var files = new FaultyFiles { OnCreateNew = new UnauthorizedAccessException("synthetic") };
        var station = await world.ReadyAsync(files: files);

        var saved = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        var started = await station.Console.StartAsync(None);

        Assert.Equal(1, files.CreateNewCalls);
        Assert.False(saved.Ok);
        Assert.Contains("Not saved and not sent: the local safety record could not be written", saved.Message);
        Assert.DoesNotContain(world.Backend.Requests, IsProfileSave);
        Assert.Null(station.SaveGuard.For(world.A));
        // Nothing was sent, so nothing is pending.
        Assert.True(started.Ok, started.Message);
        Assert.Empty(Directory.GetFiles(station.StateDirectory, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_to_update_the_record_after_a_settled_save_keeps_the_product_blocked(bool refused)
    {
        var world = new World();
        var files = new FaultyFiles();
        var station = await world.ReadyAsync(files: files);
        // The record can be written when the save starts, and not when it is settled.
        world.Backend.Before = request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                files.OnReplace = new IOException("synthetic: disk full");
            }

            return Task.CompletedTask;
        };

        var saved = await station.Editor.SaveLimitsAsync(world.A, "70", refused ? "0" : "12", None);
        var blocker = station.Console.StartBlocker;
        var started = await station.Console.StartAsync(None);
        var onDisk = await File.ReadAllTextAsync(station.SaveGuard.FilePath);

        Assert.False(saved.Ok);
        Assert.Contains("could not be updated", saved.Message);
        Assert.NotNull(station.SaveGuard.For(world.A));
        Assert.Contains("could not be removed from the local safety record", blocker);
        Assert.False(started.Ok);
        // The file still holds the entry: a restart is blocked too.
        Assert.Contains(world.A.ToString(), onDisk);
    }

    [Fact]
    public async Task Confirmed_and_refused_saves_still_behave_as_before()
    {
        var world = new World();
        var station = await world.ReadyAsync();

        var refused = await station.Editor.SaveLimitsAsync(world.A, "70", "0", None);
        var afterRefusal = station.Console.StartBlocker;
        var confirmed = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        var started = await station.Console.StartAsync(None);

        Assert.False(refused.Ok);
        Assert.Null(afterRefusal);
        Assert.True(confirmed.Ok, confirmed.Message);
        Assert.True(started.Ok, started.Message);
        Assert.Equal((2, 70m), (station.Console.Profile!.VersionNumber, station.Console.Profile.MinCameraScore));
        Assert.Empty(station.SaveGuard.All);
    }

    // --- SecurityException while the record is updated ----------------------------------------

    public static TheoryData<string, Exception> ReportedWriteFaults => new()
    {
        { "security", new SecurityException("synthetic") },
        { "denied", new UnauthorizedAccessException("synthetic") },
        { "disk", new IOException("synthetic") },
    };

    [Theory]
    [MemberData(nameof(ReportedWriteFaults))]
    public async Task Clear_that_cannot_be_written_is_refused_and_the_blocker_stays_at_once(string kind, Exception fault)
    {
        var world = new World();
        var files = new FaultyFiles();
        var station = await world.ReadyAsync(files: files);
        Assert.True(station.SaveGuard.TryBegin(world.A, "A", 70m, 12, 1).Ok);
        station.SaveGuard.MarkRefreshRequired(world.A, 2);
        var before = station.SaveGuard.For(world.A);

        files.OnReplace = fault;
        var cleared = station.SaveGuard.Clear(world.A);

        Assert.False(string.IsNullOrEmpty(kind));
        Assert.False(cleared.Ok);
        Assert.Contains($"could not be updated ({fault.GetType().Name})", cleared.Message);
        Assert.Equal(before, station.SaveGuard.For(world.A));
        Assert.Contains("could not be removed from the local safety record", station.SaveGuard.BlockerFor(world.A));
        Assert.False((await station.Console.StartAsync(None)).Ok);
    }

    [Fact]
    public async Task Clear_failing_in_an_unexpected_way_puts_the_entry_back_before_the_error_goes_on()
    {
        var world = new World();
        var files = new FaultyFiles();
        var station = await world.ReadyAsync(files: files);
        Assert.True(station.SaveGuard.TryBegin(world.A, "A", 70m, 12, 1).Ok);
        station.SaveGuard.MarkRefreshRequired(world.A, 2);

        files.OnReplace = new InvalidOperationException("synthetic");
        Assert.Throws<InvalidOperationException>(() => station.SaveGuard.Clear(world.A));

        Assert.NotNull(station.SaveGuard.For(world.A));
        Assert.Contains("could not be removed from the local safety record", station.SaveGuard.BlockerFor(world.A));
        Assert.False((await station.Console.StartAsync(None)).Ok);
    }

    [Theory]
    [InlineData("replace", false)]
    [InlineData("replace", true)]
    [InlineData("create", false)]
    [InlineData("create", true)]
    public async Task SecurityException_while_a_settled_save_is_cleared_keeps_the_product_blocked_now_and_after_a_restart(
        string where, bool refused)
    {
        var world = new World();
        var files = new FaultyFiles();
        var station = await world.ReadyAsync(files: files);
        // Written when the save starts; every later update of the record throws SecurityException.
        world.Backend.Before = request =>
        {
            if (IsProfileSave(request))
            {
                if (where == "replace")
                {
                    files.OnReplace = new SecurityException("synthetic");
                }
                else
                {
                    files.OnCreateNew = new SecurityException("synthetic");
                }
            }

            return Task.CompletedTask;
        };

        var saved = await station.Editor.SaveLimitsAsync(world.A, "70", refused ? "0" : "12", None);
        var guardBlocker = station.SaveGuard.BlockerFor(world.A);
        var consoleBlocker = station.Console.StartBlocker;
        var started = await station.Console.StartAsync(None);
        station.Exit();
        var restarted = await world.ReadyAsync(station.StateDirectory);
        var startedAfterRestart = await restarted.Console.StartAsync(None);

        // Reported, not treated as success.
        Assert.False(saved.Ok);
        Assert.Contains("could not be updated (SecurityException)", saved.Message);
        // Blocked at once, without a restart.
        Assert.NotNull(station.SaveGuard.For(world.A));
        Assert.Contains("could not be removed from the local safety record", guardBlocker);
        Assert.Equal(guardBlocker, consoleBlocker);
        Assert.False(started.Ok);
        // The entry on disk survives: blocked after the restart too, as an unknown outcome.
        Assert.Null(restarted.SaveGuard.Fault);
        Assert.Contains("is unknown and cannot be established from this client", restarted.SaveGuard.BlockerFor(world.A));
        Assert.False(startedAfterRestart.Ok);
        // Sent once, never again.
        Assert.Single(world.Backend.Requests, IsProfileSave);
    }

    [Fact]
    public async Task SecurityException_while_an_unknown_outcome_is_recorded_keeps_the_durable_unknown_blocker()
    {
        var world = new World();
        var files = new FaultyFiles();
        var station = await world.ReadyAsync(files: files);
        world.Backend.Before = request =>
        {
            if (IsProfileSave(request))
            {
                files.OnReplace = new SecurityException("synthetic");
            }

            return Task.CompletedTask;
        };
        // The backend stores it and the answer is lost: the outcome is unknown to the client.
        world.Backend.After = request =>
            IsProfileSave(request) ? throw new HttpRequestException("synthetic: answer lost") : Task.CompletedTask;

        var saved = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        var blocker = station.SaveGuard.BlockerFor(world.A);
        station.Exit();
        var restarted = await world.ReadyAsync(station.StateDirectory);

        Assert.False(saved.Ok);
        Assert.Contains("NOT KNOWN", saved.Message);
        Assert.Contains("is unknown and cannot be established from this client", blocker);
        Assert.Contains("is unknown and cannot be established from this client", restarted.SaveGuard.BlockerFor(world.A));
        Assert.False((await restarted.Console.StartAsync(None)).Ok);
        Assert.Single(world.Backend.Requests, IsProfileSave);
    }

    [Fact]
    public async Task SecurityException_during_the_owed_read_back_keeps_the_block_and_a_later_successful_read_back_clears_it()
    {
        var world = new World();
        var files = new FaultyFiles();
        var station = await world.ReadyAsync(files: files);
        // The save is confirmed; reading the profile back fails at first.
        var readsFail = true;
        world.Backend.Before = request =>
            readsFail && request.Method == HttpMethod.Get && request.Path.EndsWith("/barcode-profile", StringComparison.Ordinal)
                ? throw new HttpRequestException("synthetic: not reachable")
                : Task.CompletedTask;
        var saved = await station.Editor.SaveLimitsAsync(world.A, "70", "12", None);
        Assert.False(saved.Ok);
        Assert.Equal(ProfileSaveState.RefreshRequired, station.SaveGuard.For(world.A)!.State);

        readsFail = false;
        files.OnReplace = new SecurityException("synthetic");
        var failedClear = await station.Editor.ReadBackendProfileAsync(world.A, None);
        var blocked = station.Console.StartBlocker;
        var startedWhileBlocked = await station.Console.StartAsync(None);

        files.OnReplace = null;
        var read = await station.Editor.ReadBackendProfileAsync(world.A, None);
        var started = await station.Console.StartAsync(None);

        Assert.False(failedClear.Ok);
        Assert.Contains("could not be updated (SecurityException)", failedClear.Message);
        Assert.Contains("could not be removed from the local safety record", blocked);
        Assert.False(startedWhileBlocked.Ok);
        // Successful cleanup still ends the block.
        Assert.True(read.Ok, read.Message);
        Assert.Null(station.SaveGuard.For(world.A));
        Assert.Null(station.SaveGuard.BlockerFor(world.A));
        Assert.True(started.Ok, started.Message);
        Assert.DoesNotContain(world.A.ToString(), await File.ReadAllTextAsync(station.SaveGuard.FilePath));
        Assert.Single(world.Backend.Requests, IsProfileSave);
    }

    // --- real Windows faults ---------------------------------------------------------------

    [Fact]
    public async Task Record_locked_by_another_process_handle_is_a_fault()
    {
        var world = new World();
        var directory = FakeStation.NewStateDirectory();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ProfileSaveGuard.FileName);
        await File.WriteAllTextAsync(path, """{"Format":1,"Saves":[]}""");
        await using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var station = await world.ReadyAsync(directory);

            Assert.Contains("IOException", station.SaveGuard.Fault);
            await AssertBlockedEverywhere(world, station);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task Record_whose_read_access_is_denied_is_a_fault_and_is_left_unchanged()
    {
        Assert.True(OperatingSystem.IsWindows());
        var world = new World();
        var directory = FakeStation.NewStateDirectory();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ProfileSaveGuard.FileName);
        const string content = """{"Format":1,"Saves":[]}""";
        await File.WriteAllTextAsync(path, content);
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        security.AddAccessRule(deny);
        file.SetAccessControl(security);
        try
        {
            // File.Exists can say "false" here; the guard does not ask it.
            var station = await world.ReadyAsync(directory);

            Assert.Contains("UnauthorizedAccessException", station.SaveGuard.Fault);
            await AssertBlockedEverywhere(world, station);
        }
        finally
        {
            security = file.GetAccessControl();
            security.RemoveAccessRule(deny);
            file.SetAccessControl(security);
        }

        Assert.Equal(content, await File.ReadAllTextAsync(path));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task State_folder_that_cannot_be_listed_is_a_fault()
    {
        Assert.True(OperatingSystem.IsWindows());
        var world = new World();
        var directory = FakeStation.NewStateDirectory();
        Directory.CreateDirectory(directory);
        var deny = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var folder = new DirectoryInfo(directory);
        var security = folder.GetAccessControl();
        security.AddAccessRule(deny);
        folder.SetAccessControl(security);
        try
        {
            var station = await world.ReadyAsync(directory);

            Assert.Contains("UnauthorizedAccessException", station.SaveGuard.Fault);
            await AssertBlockedEverywhere(world, station);
        }
        finally
        {
            security = folder.GetAccessControl();
            security.RemoveAccessRule(deny);
            folder.SetAccessControl(security);
        }
    }

    [Fact]
    public async Task State_path_that_is_a_file_is_a_fault()
    {
        var world = new World();
        var path = Path.Combine(FakeStation.NewStateDirectory(), "state");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not a folder");

        var station = await world.ReadyAsync(path);

        await AssertBlockedEverywhere(world, station);
    }

    // --- ownership inside one process --------------------------------------------------------

    [Fact]
    public void A_second_owner_of_the_same_folder_is_refused_in_the_same_process()
    {
        var directory = FakeStation.NewStateDirectory();
        var first = StateDirectoryLock.Acquire(directory);

        var second = Assert.Throws<StateDirectoryUnavailableException>(() => StateDirectoryLock.Acquire(directory));
        var spelledDifferently = Assert.Throws<StateDirectoryUnavailableException>(
            () => StateDirectoryLock.Acquire(directory.ToUpperInvariant() + Path.AltDirectorySeparatorChar));
        first.Dispose();
        using var after = StateDirectoryLock.Acquire(directory);
        using var elsewhere = StateDirectoryLock.Acquire(FakeStation.NewStateDirectory());

        Assert.Contains("already running with the same state folder", second.Message);
        Assert.NotNull(spelledDifferently);
        Assert.Equal(StateDirectoryLock.Canonical(directory), after.Directory);
    }

    [Fact]
    public void Equivalent_spellings_give_one_identity_and_the_name_reveals_no_path()
    {
        var directory = Path.Combine(Path.GetTempPath(), "SmartTrackV2-tests", "Same");
        string[] spellings =
        [
            directory,
            directory.ToLowerInvariant(),
            directory + Path.DirectorySeparatorChar,
            directory.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.Combine(directory, "..", "Same"),
            "  " + directory + "  ",
        ];

        var names = spellings.Select(StateDirectoryLock.MutexName).Distinct().ToList();
        var other = StateDirectoryLock.MutexName(Path.Combine(Path.GetTempPath(), "SmartTrackV2-tests", "Other"));

        Assert.Single(names);
        Assert.NotEqual(names[0], other);
        Assert.StartsWith(@"Global\SmartTrackV2.StateDirectory.", names[0]);
        Assert.DoesNotContain("SmartTrackV2-tests", names[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_record_cannot_be_read_without_owning_the_folder()
    {
        // The only constructor takes the ownership; there is no way around it.
        var constructors = typeof(ProfileSaveGuard).GetConstructors();

        Assert.All(constructors, constructor =>
            Assert.Equal(typeof(StateDirectoryLock), constructor.GetParameters()[0].ParameterType));
        Assert.Throws<ArgumentNullException>(() => new ProfileSaveGuard(null!, TimeProvider.System));
    }
}
