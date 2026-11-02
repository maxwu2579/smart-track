using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.ClientCore.Presentation;

namespace SmartTrack.ClientCore.Tests;

/// <summary>A COM registry stand-in: what is registered, and in which bitness view. Nothing is created.</summary>
internal sealed class FakeComRegistry : IComRegistrationSource
{
    private readonly Dictionary<(string ProgId, bool SixtyFour), ComClassRegistration> _entries = [];

    public bool IsWindows { get; init; } = true;

    public bool Is64BitProcess { get; init; } = true;

    public Exception? Failure { get; init; }

    public FakeComRegistry With(string progId, bool sixtyFourBitView, string threadingModel = "Apartment")
    {
        _entries[(progId, sixtyFourBitView)] = new("{00000000-0000-0000-0000-000000000001}", InProcess: true, threadingModel);
        return this;
    }

    public ComClassRegistration? Find(string progId, bool sixtyFourBitView)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        return _entries.GetValueOrDefault((progId, sixtyFourBitView));
    }
}

/// <summary>
/// Preparation of the real MX Component binding (Phase 2, development): the COM
/// registration probe (missing SDK, architecture mismatch), the unconfirmed Reject
/// signal behaviour that keeps real writes disabled, the logical station, session
/// creation failures, timeouts, and closing the driver while a call is running.
/// Local doubles only: no MX Component, no PLC, no COM object is created.
/// </summary>
public class MxComponentBindingTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static PlcOptions Real(string device = "M420", int station = 1, int timeout = 1, bool signalConfirmed = true) => new()
    {
        Mode = PlcOptions.MxComponentMode, RealDeviceWriteApproved = true, LogicalStationNumber = station,
        RejectDevice = device, OperationTimeoutSeconds = timeout,
        RejectSignalBehaviour = signalConfirmed ? PlcOptions.SignalOnOnly : PlcOptions.SignalUnconfirmed,
        // The other write conditions of this round; the window is a test value, not a factory value.
        FieldInterfaceConfirmed = signalConfirmed, RejectTimeWindowMilliseconds = signalConfirmed ? 60000 : 0,
    };

    private static MxComponentRejectDriver Driver(IMxComponentSessionFactory factory, PlcOptions options) =>
        new(Options.Create(options), factory, NullLogger<MxComponentRejectDriver>.Instance);

    private static Task<DriverResult> Send(MxComponentRejectDriver driver) => driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), None);

    private static async Task Eventually(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "condition not reached in time");
            await Task.Delay(20);
        }
    }

    // --- the missing SDK and architecture mismatch -------------------------------------------

    [Fact]
    public async Task Mx_component_not_installed_is_unavailable_and_a_reject_request_writes_nothing()
    {
        var factory = new ComMxComponentSessionFactory(new FakeComRegistry());

        Assert.False(factory.IsAvailable(out var reason));
        Assert.Equal("MX Component unavailable: not installed on this PC (no ActUtlType COM registration).", reason);
        Assert.Null(factory.TryCreate(1, out _));
        using var driver = Driver(factory, Real());
        Assert.Equal(DriverResult.Failed, await Send(driver));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_registration_for_the_other_bitness_only_is_an_architecture_mismatch(bool sixtyFourBitProcess)
    {
        var registry = new FakeComRegistry { Is64BitProcess = sixtyFourBitProcess }
            .With("ActUtlType.ActUtlType", sixtyFourBitView: !sixtyFourBitProcess);
        var factory = new ComMxComponentSessionFactory(registry);

        var status = factory.Probe();
        Assert.False(status.Registered);
        Assert.False(factory.IsAvailable(out var reason));
        Assert.Contains("architecture mismatch", reason);
        Assert.Contains(sixtyFourBitProcess ? "registered for 32-bit processes only" : "registered for 64-bit processes only", reason);
        Assert.Null(factory.TryCreate(1, out _));
    }

    [Fact]
    public void A_matching_registration_is_available_but_creating_a_missing_class_is_an_honest_failure()
    {
        // The registry stand-in claims ActUtlType64 is registered; on this PC it is not, so creating it fails.
        var registry = new FakeComRegistry { Is64BitProcess = true }.With("ActUtlType64.ActUtlType64", sixtyFourBitView: true, "Both");
        using var factory = new ComMxComponentSessionFactory(registry);

        var status = factory.Probe();
        Assert.True(status.Registered);
        Assert.Equal("ActUtlType64.ActUtlType64", status.ProgId);
        Assert.Equal("Both", status.Registration!.ThreadingModel);
        Assert.True(factory.IsAvailable(out var reason));
        Assert.Equal("", reason);
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(factory.TryCreate(1, out var why));
            Assert.Contains("ActUtlType64.ActUtlType64 could not be created", why);
        }
    }

    [Fact]
    public void An_unreadable_registry_or_a_non_windows_system_is_unavailable_without_an_exception()
    {
        var unreadable = new ComMxComponentSessionFactory(new FakeComRegistry { Failure = new UnauthorizedAccessException() });
        var notWindows = new ComMxComponentSessionFactory(new FakeComRegistry { IsWindows = false }.With("ActUtlType.ActUtlType", true));

        Assert.False(unreadable.IsAvailable(out var unreadableReason));
        Assert.Equal("MX Component unavailable: its COM registration could not be read.", unreadableReason);
        Assert.False(notWindows.IsAvailable(out var notWindowsReason));
        Assert.Equal("MX Component unavailable: it needs Windows.", notWindowsReason);
    }

    [Fact]
    public void The_windows_registry_reader_finds_a_standard_class_and_nothing_for_an_unknown_progid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Read-only lookups of a class every Windows installation registers; no object is created.
        var source = new WindowsComRegistrationSource();
        var known = source.Find("Scripting.FileSystemObject", source.Is64BitProcess);

        Assert.NotNull(known);
        Assert.True(known.InProcess);
        Assert.False(string.IsNullOrEmpty(known.ThreadingModel));
        Assert.Null(source.Find("SmartTrack.NoSuchClass.ForTests", sixtyFourBitView: true));
        Assert.Null(source.Find("SmartTrack.NoSuchClass.ForTests", sixtyFourBitView: false));
    }

    [Fact]
    public void The_default_dependencies_use_the_registry_probe_and_the_panel_explains_why_mx_component_is_unavailable()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SmartTrack:Environment"] = "Development", ["SmartTrack:ApiBaseUrl"] = "http://127.0.0.1:1",
            ["SmartTrack:StateDirectory"] = FakeStation.NewStateDirectory(),
            ["Plc:Mode"] = "MxComponent", ["Plc:RealDeviceWriteApproved"] = "true",
            ["Plc:LogicalStationNumber"] = "1", ["Plc:RejectDevice"] = "M420",
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IComRegistrationSource>(new FakeComRegistry { Is64BitProcess = true }.With("ActUtlType.ActUtlType", false));
        using var provider = services.AddSmartTrackClientCore(configuration).BuildServiceProvider();

        var view = PlcStatusView.Describe(
            provider.GetRequiredService<IOptions<PlcOptions>>().Value, provider.GetRequiredService<IMxComponentSessionFactory>());

        Assert.IsType<ComMxComponentSessionFactory>(provider.GetRequiredService<IMxComponentSessionFactory>());
        Assert.Contains("architecture mismatch", view.ModeText);
        Assert.Contains("writes DISABLED", view.SignalText);
        Assert.False(view.RealPlcAvailable);
    }

    // --- the unconfirmed Reject signal behaviour keeps real writes disabled -------------------

    [Fact]
    public void Startup_accepts_an_unconfirmed_on_only_or_pulse_signal_behaviour_and_nothing_else()
    {
        var validator = new PlcOptionsValidator();

        Assert.Equal(PlcOptions.SignalUnconfirmed, new PlcOptions().RejectSignalBehaviour);
        Assert.True(validator.Validate(null, Real(signalConfirmed: false)).Succeeded);
        Assert.True(validator.Validate(null, Real(signalConfirmed: true)).Succeeded);
        foreach (var behaviour in new[] { "OnThenOff", "pulse", "onlyon", "ononly", "" })
        {
            var options = Real();
            options.RejectSignalBehaviour = behaviour;
            var result = validator.Validate(null, options);
            Assert.True(result.Failed, behaviour);
            Assert.Contains("Plc:RejectSignalBehaviour must be Unconfirmed, OnOnly (write 1) or Pulse (write 1, then 0)", result.FailureMessage);
        }

        // "10" (Pulse) needs its pulse time; without one it is refused and writes stay disabled.
        foreach (var (milliseconds, ok) in new[] { (0, false), (19, false), (20, true), (200, true), (5000, true), (5001, false) })
        {
            var options = Real();
            options.RejectSignalBehaviour = PlcOptions.SignalPulse;
            options.RejectPulseMilliseconds = milliseconds;
            Assert.Equal(ok, validator.Validate(null, options).Succeeded);
            Assert.Equal(ok, options.RejectSignalConfirmed);
        }
    }

    [Fact]
    public async Task With_the_signal_behaviour_unconfirmed_an_approved_driver_opens_and_writes_nothing()
    {
        var factory = new RecordingMxFactory();
        using var driver = Driver(factory, Real(signalConfirmed: false));

        Assert.Equal(DriverResult.Failed, await Send(driver));
        Assert.Equal(DriverResult.Failed, await Send(driver));

        Assert.Empty(factory.Sessions);
        Assert.Equal(0, factory.Writes);
    }

    // --- logical station, session creation, errors and timeouts ----------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1023)]
    public async Task The_configured_logical_station_is_the_one_opened(int station)
    {
        var factory = new RecordingMxFactory();
        using var driver = Driver(factory, Real("M430", station));

        Assert.Equal(DriverResult.Acknowledged, await Send(driver));

        Assert.Equal([station], factory.Stations);
        Assert.Equal(["Open", "SetDevice M430=1"], Assert.Single(factory.Sessions).Calls);
    }

    private sealed class ThrowingFactory : IMxComponentSessionFactory
    {
        public bool IsAvailable(out string unavailableReason)
        {
            unavailableReason = "";
            return true;
        }

        public IMxComponentSession? TryCreate(int logicalStationNumber, out string unavailableReason) =>
            throw new COMException("synthetic: class not registered", unchecked((int)0x80040154));
    }

    [Fact]
    public async Task A_session_that_cannot_be_created_is_a_known_failure()
    {
        using var driver = Driver(new ThrowingFactory(), Real());

        Assert.Equal(DriverResult.Failed, await Send(driver));
    }

    [Fact]
    public async Task An_open_that_throws_or_does_not_answer_is_a_known_failure_and_never_writes()
    {
        using var release = new ManualResetEventSlim(false);
        var opens = 0;
        var factory = new RecordingMxFactory(() => new RecordingMxSession
        {
            OpenResult = () => Interlocked.Increment(ref opens) switch
            {
                1 => throw new COMException("synthetic"),
                2 => release.Wait(TimeSpan.FromSeconds(30)) ? 0 : 0,
                _ => 0,
            },
        });
        using var driver = Driver(factory, Real(timeout: 1));

        Assert.Equal(DriverResult.Failed, await Send(driver));
        Assert.Equal(DriverResult.Failed, await Send(driver)); // the open does not answer in time
        release.Set();
        await Eventually(() => factory.Sessions[1].Disposed);

        // The late open succeeded, but its request was already reported as not written: no write follows it.
        Assert.Equal(0, factory.Writes);
        Assert.Equal(["Open", "Close"], factory.Sessions[1].Calls);
        Assert.All(factory.Sessions, session => Assert.False(session.ClosedWhileBusy));
    }

    [Fact]
    public async Task A_cancelled_request_while_the_write_runs_is_uncertain_and_not_resent()
    {
        using var release = new ManualResetEventSlim(false);
        var factory = new RecordingMxFactory(() => new RecordingMxSession
        {
            SetResult = (_, _) => release.Wait(TimeSpan.FromSeconds(30)) ? 0 : 0,
        });
        using var driver = Driver(factory, Real(timeout: 5));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Assert.Equal(DriverResult.Uncertain, await driver.SendRejectAsync(Guid.NewGuid(), Guid.NewGuid(), cancel.Token));
        release.Set();
        await Eventually(() => factory.Sessions[0].Disposed);

        Assert.Equal(1, factory.Writes);
        Assert.False(factory.Sessions[0].ClosedWhileBusy);
    }

    // --- closing the driver while a call is running ------------------------------------------

    [Fact]
    public async Task Closing_the_driver_during_a_write_never_closes_the_session_underneath_it()
    {
        using var writing = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var factory = new RecordingMxFactory(() => new RecordingMxSession
        {
            SetResult = (_, _) =>
            {
                writing.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 0;
            },
        });
        var driver = Driver(factory, Real(timeout: 10));
        var request = Send(driver);
        Assert.True(writing.Wait(TimeSpan.FromSeconds(10)));

        var watch = Stopwatch.StartNew();
        driver.Dispose();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), "Dispose must not wait for the running write");

        var session = Assert.Single(factory.Sessions);
        Assert.DoesNotContain("Close", session.Calls);
        Assert.False(session.Disposed);
        Assert.Equal(DriverResult.Failed, await Send(driver)); // closed: nothing new starts

        release.Set();
        // The running write keeps its own outcome and then closes the session itself.
        Assert.Equal(DriverResult.Acknowledged, await request);
        await Eventually(() => session.Disposed);
        Assert.Equal(["Open", "SetDevice M420=1", "Close"], session.Calls);
        Assert.Equal(1, session.DisposeCount);
        Assert.False(session.ClosedWhileBusy);
        Assert.Equal(1, factory.Writes);
        Assert.Single(factory.Sessions);
    }

    [Theory]
    [InlineData(0)]          // the late Open succeeds
    [InlineData(0x01808001)] // the late Open fails
    public async Task Closing_the_driver_while_open_is_pending_never_lets_that_request_write(int openResult)
    {
        using var opening = new ManualResetEventSlim(false);
        using var releaseOpen = new ManualResetEventSlim(false);
        var factory = new RecordingMxFactory(() => new RecordingMxSession
        {
            OpenResult = () =>
            {
                opening.Set();
                releaseOpen.Wait(TimeSpan.FromSeconds(30));
                return openResult;
            },
        });
        // The timeout is far longer than the test: the request is still waiting for Open when the driver is closed.
        var driver = Driver(factory, Real(timeout: 30));
        var request = Send(driver);
        Assert.True(opening.Wait(TimeSpan.FromSeconds(10)), "Open was not reached");

        driver.Dispose();

        // Shutdown is in effect: a new request is refused at once and creates nothing.
        Assert.Equal(DriverResult.Failed, await Send(driver));
        var session = Assert.Single(factory.Sessions);
        Assert.Equal(0, session.DisposeCount); // never closed while Open runs
        Assert.False(request.IsCompleted);

        releaseOpen.Set();

        // Nothing was written: DISPATCH_FAILED, and the session was closed once, after Open returned.
        Assert.Equal(DriverResult.Failed, await request);
        Assert.Equal(["Open", "Close"], session.Calls);
        Assert.Equal(1, session.DisposeCount);
        Assert.False(session.ClosedWhileBusy);
        Assert.Equal(0, factory.Writes);
        Assert.Single(factory.Sessions);
    }

    [Fact]
    public async Task Closing_the_driver_after_a_write_that_did_not_answer_closes_the_session_only_when_it_ends()
    {
        using var release = new ManualResetEventSlim(false);
        var factory = new RecordingMxFactory(() => new RecordingMxSession
        {
            SetResult = (_, _) => release.Wait(TimeSpan.FromSeconds(30)) ? 0 : 0,
        });
        var driver = Driver(factory, Real(timeout: 1));

        Assert.Equal(DriverResult.Uncertain, await Send(driver));
        driver.Dispose();
        var session = Assert.Single(factory.Sessions);
        Assert.False(session.Disposed);

        release.Set();
        await Eventually(() => session.Disposed);
        Assert.Equal(["Open", "SetDevice M420=1", "Close"], session.Calls);
        Assert.False(session.ClosedWhileBusy);
        Assert.Equal(1, factory.Writes); // the UNCERTAIN write was not resent
    }

    [Fact]
    public async Task Closing_an_idle_driver_closes_its_session_once_and_later_requests_write_nothing()
    {
        var factory = new RecordingMxFactory();
        var driver = Driver(factory, Real());
        Assert.Equal(DriverResult.Acknowledged, await Send(driver));

        driver.Dispose();
        driver.Dispose();

        var session = Assert.Single(factory.Sessions);
        Assert.True(session.Disposed);
        Assert.Equal(["Open", "SetDevice M420=1", "Close"], session.Calls);
        Assert.Equal(DriverResult.Failed, await Send(driver));
        Assert.Equal(1, factory.Writes);
        Assert.Single(factory.Sessions);
    }

    [Fact]
    public async Task Closing_the_driver_concurrently_with_requests_never_closes_a_busy_session_and_closes_every_session()
    {
        for (var round = 0; round < 25; round++)
        {
            var factory = new RecordingMxFactory(() => new RecordingMxSession
            {
                SetResult = (_, _) =>
                {
                    Thread.Sleep(Random.Shared.Next(0, 4));
                    return 0;
                },
            });
            var driver = Driver(factory, Real(timeout: 5));
            using var start = new ManualResetEventSlim(false);
            var requests = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                start.Wait();
                return await Send(driver);
            })).ToArray();
            var closer = Task.Run(() =>
            {
                start.Wait();
                Thread.Sleep(Random.Shared.Next(0, 6));
                driver.Dispose();
            });

            start.Set();
            var results = await Task.WhenAll(requests);
            await closer;

            await Eventually(() => factory.Sessions.All(session => session.Disposed));
            Assert.All(factory.Sessions, session => Assert.False(session.ClosedWhileBusy));
            Assert.All(factory.Sessions, session => Assert.Equal(1, session.Calls.Count(call => call == "Close")));
            Assert.All(factory.Sessions, session => Assert.Equal(1, session.DisposeCount));
            Assert.True(factory.Sessions.Count <= 1);
            // Each request wrote at most once and no request was resent.
            Assert.Equal(results.Count(result => result == DriverResult.Acknowledged), factory.Writes);
            Assert.DoesNotContain(results, result => result == DriverResult.Uncertain);
        }
    }
}
