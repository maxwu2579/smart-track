using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Logging;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.Tests;

public sealed class DiagnosticsEventLoggingTests
{
    [Fact]
    public async Task Start_refusal_start_stop_and_input_fault_are_logged_without_raw_frame()
    {
        var root = Path.Combine(Path.GetTempPath(), "stv2-event-logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var backend = new ConsoleBackend();
            var factory = backend.AddFactory("F-LOG");
            var product = backend.AddProduct(factory, "P-LOG");
            var batch = backend.AddBatch(factory, "B-LOG");
            var station = FakeStation.Over(backend);
            try
            {
                using (var provider = new FileLoggerProvider(new FileLoggerOptions { Directory = root }, new FileLogStatus()))
                using (var logs = LoggerFactory.Create(builder => builder.AddProvider(provider)))
                {
                    var console = new ProductionConsole(station.Api, station.Camera, station.Processor, station.SaveGuard,
                        logs.CreateLogger<ProductionConsole>());
                    Assert.False((await console.StartAsync(CancellationToken.None)).Ok);
                    Assert.True((await console.LoadFactoriesAsync(CancellationToken.None)).Ok);
                    Assert.True((await console.SelectProductAsync(product, CancellationToken.None)).Ok);
                    Assert.True(console.SelectBatch(batch).Ok);
                    Assert.True(console.LockBatch().Ok);
                    Assert.True((await console.StartAsync(CancellationToken.None)).Ok);
                    Assert.NotNull(console.EmitFrame("RAW_FRAME_MUST_NOT_BE_LOGGED"));
                    Assert.True(console.Stop().Ok);
                }
                var text = string.Join("\n", Directory.GetFiles(root).Select(File.ReadAllText));
                Assert.Contains("Production Start refused", text);
                Assert.Contains("Production Start accepted. Session=1 Product=P-LOG Batch=B-LOG", text);
                Assert.Contains("Production Stop. Session=1 Product=P-LOG Batch=B-LOG", text);
                Assert.Contains("Camera input FAULT Kind=", text);
                Assert.DoesNotContain("RAW_FRAME_MUST_NOT_BE_LOGGED", text);
            }
            finally
            {
                station.Exit();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
