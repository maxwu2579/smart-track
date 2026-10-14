using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartTrack.ClientCore;
using SmartTrack.ClientCore.Production;

// A separate operating-system process for the multi-process tests of the state
// folder ownership. It builds ClientCore exactly as the client does (the same
// service registration, so the same ownership and the same safety record) and
// is driven through stdin/stdout:
//
//   start    -> "OWNER saves=<n> fault=<none|yes>"  or  "REFUSED <message>" (exit code 3)
//   unknown <productId>  -> records an unsettled save with an unknown outcome -> "MARKED <ok>"
//   blocker <productId>  -> "BLOCKER <reason or none>"
//   exit     -> releases everything -> "EXITED" (exit code 0)
//
// Test support only. It opens no network connection and touches no device.

if (args.Length != 1)
{
    Console.WriteLine("USAGE SmartTrack.StateLockProbe <state directory>");
    return 2;
}

var configuration = new ConfigurationBuilder()
    .AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["SmartTrack:Environment"] = "Test",
        // Never contacted: the probe only uses the ownership and the safety record.
        ["SmartTrack:ApiBaseUrl"] = "http://127.0.0.1:9",
        ["SmartTrack:StateDirectory"] = args[0],
    })
    .Build();

using var provider = new ServiceCollection().AddLogging().AddSmartTrackClientCore(configuration).BuildServiceProvider();
try
{
    _ = provider.GetRequiredService<StateDirectoryLock>();
}
catch (StateDirectoryUnavailableException ex)
{
    Console.WriteLine($"REFUSED {ex.Message}");
    return 3;
}

var guard = provider.GetRequiredService<ProfileSaveGuard>();
Console.WriteLine($"OWNER saves={guard.All.Count} fault={(guard.Fault is null ? "none" : "yes")}");
while (Console.ReadLine() is { } line)
{
    var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
    switch (parts)
    {
        case ["unknown", var id]:
            var begun = guard.TryBegin(Guid.Parse(id), "PROBE", 70m, 12, 1);
            guard.MarkUnknown(Guid.Parse(id));
            Console.WriteLine($"MARKED {begun.Ok}");
            break;
        case ["blocker", var id]:
            Console.WriteLine($"BLOCKER {guard.BlockerFor(Guid.Parse(id)) ?? "none"}");
            break;
        case ["exit"]:
            Console.WriteLine("EXITED");
            return 0;
        default:
            Console.WriteLine("UNKNOWN COMMAND");
            break;
    }
}

return 0;
