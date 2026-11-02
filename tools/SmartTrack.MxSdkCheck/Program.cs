using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartTrack.MxSdkCheck;

// B1 offline MX Component SDK check. See README.md. Arguments: [--out <folder>] [--step-timeout-seconds <n>]
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("The B1 check runs on Windows only. B1 NOT EXECUTED.");
    return 2;
}

var output = Path.Combine(Environment.CurrentDirectory, "mx-b1-check-results");
var timeout = TimeSpan.FromSeconds(30);
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out" when i + 1 < args.Length:
            output = Path.GetFullPath(args[++i]);
            break;
        case "--step-timeout-seconds" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 600:
            timeout = TimeSpan.FromSeconds(seconds);
            i++;
            break;
        default:
            Console.Error.WriteLine("Usage: SmartTrack.MxSdkCheck [--out <folder>] [--step-timeout-seconds <1-600>]");
            return 64;
    }
}

Console.OutputEncoding = Encoding.UTF8;
var report = new B1Check(new WindowsB1Host(), timeout).Run();
var text = B1Text.Render(report);
Console.Write(text);

try
{
    Directory.CreateDirectory(output);
    var name = $"mx-b1-check-{report.StartedAt:yyyyMMdd-HHmmss}-{report.Process.Machine}";
    var textPath = Path.Combine(output, name + ".txt");
    var jsonPath = Path.Combine(output, name + ".json");
    File.WriteAllText(textPath, text, new UTF8Encoding(true));
    File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, new JsonSerializerOptions
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    }), new UTF8Encoding(false));
    Console.WriteLine($"Saved: {textPath}");
    Console.WriteLine($"Saved: {jsonPath}");
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"The results could not be saved to {output}: {exception.Message}. Copy the text above instead.");
}

Console.WriteLine($"Exit code {report.ExitCode} (0 executed without failure, 1 failures or differences, 2 not executed, 3 incomplete).");
return report.ExitCode;
