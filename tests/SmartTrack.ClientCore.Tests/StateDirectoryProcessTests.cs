using System.Diagnostics;
using Xunit.Abstractions;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Ownership of a client state folder between real operating-system processes.
/// Each "client" is a separate process (tests/SmartTrack.StateLockProbe) that
/// builds ClientCore with the client's own service registration, so the same
/// named mutex and the same durable record are used as in SmartTrack.Client.
/// </summary>
public class StateDirectoryProcessTests(ITestOutputHelper output)
{
    private static readonly Guid ProductA = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");

    /// <summary>One probe process, driven line by line.</summary>
    private sealed class Probe : IDisposable
    {
        private readonly Process _process;

        private Probe(Process process, string first)
        {
            _process = process;
            First = first;
        }

        public string First { get; }

        public int Id => _process.Id;

        public bool IsOwner => First.StartsWith("OWNER ", StringComparison.Ordinal);

        public static Probe Start(string directory)
        {
            var start = new ProcessStartInfo
            {
                FileName = DotNet(),
                ArgumentList = { ProbeAssembly(), directory },
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var process = Process.Start(start) ?? throw new InvalidOperationException("The probe did not start.");
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            return new Probe(process, ReadLine(process));
        }

        public string Send(string command)
        {
            _process.StandardInput.WriteLine(command);
            _process.StandardInput.Flush();
            return ReadLine(_process);
        }

        /// <summary>Ends normally: the ownership is released by the process itself.</summary>
        public int Exit()
        {
            Assert.Equal("EXITED", Send("exit"));
            Assert.True(_process.WaitForExit(15000));
            return _process.ExitCode;
        }

        /// <summary>Ends like a crash: killed, nothing released by the process.</summary>
        public void Crash()
        {
            _process.Kill(entireProcessTree: true);
            Assert.True(_process.WaitForExit(15000));
        }

        public int WaitForExit()
        {
            Assert.True(_process.WaitForExit(15000));
            return _process.ExitCode;
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(15000);
            }

            _process.Dispose();
        }

        private static string ReadLine(Process process)
        {
            var line = process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
            return line ?? $"ENDED exit={(process.WaitForExit(5000) ? process.ExitCode : -1)}";
        }

        private static string ProbeAssembly()
        {
            // tests\SmartTrack.ClientCore.Tests\bin\<Configuration>\net10.0\ -> the probe's twin folder.
            var path = Path.Combine(
                AppContext.BaseDirectory.Replace("SmartTrack.ClientCore.Tests", "SmartTrack.StateLockProbe", StringComparison.Ordinal),
                "SmartTrack.StateLockProbe.dll");
            Assert.True(File.Exists(path), $"The probe was not built: {path}");
            return path;
        }

        private static string DotNet()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                var local = Path.Combine(directory.FullName, ".dotnet", "dotnet.exe");
                if (File.Exists(local))
                {
                    return local;
                }
            }

            return "dotnet";
        }
    }

    [Fact]
    public void Second_process_on_the_same_state_folder_is_refused_and_a_new_one_may_start_after_a_normal_exit()
    {
        var directory = FakeStation.NewStateDirectory();
        using var first = Probe.Start(directory);
        using var second = Probe.Start(directory);
        var secondExit = second.WaitForExit();
        var firstExit = first.Exit();
        using var third = Probe.Start(directory);
        output.WriteLine($"first ({first.Id}): {first.First}\nsecond ({second.Id}): {second.First}\nthird ({third.Id}): {third.First}");

        Assert.True(first.IsOwner, first.First);
        Assert.StartsWith("REFUSED Another Smart Track V2 client is already running with the same state folder", second.First);
        Assert.Equal(3, secondExit);
        Assert.Equal(0, firstExit);
        Assert.True(third.IsOwner, third.First);
        Assert.Equal(0, third.Exit());
    }

    [Fact]
    public void Process_started_before_the_first_one_records_an_unknown_save_cannot_bypass_it()
    {
        var directory = FakeStation.NewStateDirectory();
        using var first = Probe.Start(directory);
        // B starts while the record is still empty: it is refused instead of reading an empty record.
        using var early = Probe.Start(directory);
        var earlyExit = early.WaitForExit();
        var marked = first.Send($"unknown {ProductA}");
        var blockedInFirst = first.Send($"blocker {ProductA}");
        first.Exit();
        using var later = Probe.Start(directory);
        var blockedInLater = later.Send($"blocker {ProductA}");
        output.WriteLine($"{early.First}\n{blockedInFirst}\n{later.First}\n{blockedInLater}");

        Assert.True(first.IsOwner);
        Assert.StartsWith("REFUSED", early.First);
        Assert.Equal(3, earlyExit);
        Assert.Equal("MARKED True", marked);
        Assert.Contains("is unknown and cannot be established from this client", blockedInFirst);
        // The next process reads the durable record and enforces it.
        Assert.Equal("OWNER saves=1 fault=none", later.First);
        Assert.Contains("is unknown and cannot be established from this client", blockedInLater);
        later.Exit();
    }

    [Fact]
    public void Crashed_process_does_not_prevent_a_restart_and_its_unknown_save_is_enforced_after_it()
    {
        var directory = FakeStation.NewStateDirectory();
        using var crashing = Probe.Start(directory);
        Assert.True(crashing.IsOwner);
        Assert.Equal("MARKED True", crashing.Send($"unknown {ProductA}"));

        crashing.Crash();
        using var replacement = Probe.Start(directory);
        var blocked = replacement.Send($"blocker {ProductA}");
        var other = replacement.Send($"blocker {Guid.NewGuid()}");
        output.WriteLine($"{replacement.First}\n{blocked}");

        // The mutex of the killed process was released by Windows.
        Assert.Equal("OWNER saves=1 fault=none", replacement.First);
        Assert.Contains("is unknown and cannot be established from this client", blocked);
        Assert.Equal("BLOCKER none", other);
        replacement.Exit();
    }

    [Fact]
    public void Processes_on_separate_state_folders_run_side_by_side()
    {
        using var one = Probe.Start(FakeStation.NewStateDirectory());
        using var two = Probe.Start(FakeStation.NewStateDirectory());

        Assert.True(one.IsOwner, one.First);
        Assert.True(two.IsOwner, two.First);
        Assert.Equal(0, one.Exit());
        Assert.Equal(0, two.Exit());
    }

    [Fact]
    public void Another_spelling_of_the_same_folder_is_the_same_owner()
    {
        var directory = FakeStation.NewStateDirectory();
        Directory.CreateDirectory(directory);
        var parent = Path.GetDirectoryName(directory)!;
        var name = Path.GetFileName(directory);
        string[] spellings =
        [
            directory.ToUpperInvariant(),
            directory + Path.DirectorySeparatorChar,
            directory.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.Combine(parent, name, "..", name),
            Path.Combine(parent, ".", name),
        ];

        using var owner = Probe.Start(directory);
        var refused = spellings.Select(spelling =>
        {
            using var probe = Probe.Start(spelling);
            probe.WaitForExit();
            return (spelling, probe.First);
        }).ToList();
        foreach (var (spelling, first) in refused)
        {
            output.WriteLine($"{spelling} -> {first}");
        }

        Assert.True(owner.IsOwner);
        Assert.All(refused, item => Assert.StartsWith("REFUSED", item.First));
        owner.Exit();
    }
}
