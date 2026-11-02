using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartTrack.ClientCore.Logging;

public sealed record DiagnosticsLogDirectory(string Label, string Path);
public sealed record DiagnosticsExport(string Path, IReadOnlyList<string> Entries, IReadOnlyList<string> Notes);

/// <summary>Local files only. No configuration secrets, DPAPI, images, database or network clients are opened.</summary>
public static partial class DiagnosticsCollector
{
    public const long MaxLogBytes = 50L * 1024 * 1024;

    public static IReadOnlyList<DiagnosticsLogDirectory> Directories(string state, string installation, string? programData = null)
    {
        var instance = Path.GetDirectoryName(Path.GetFullPath(state))!;
        return new[]
        {
            new DiagnosticsLogDirectory("client", Path.Combine(state, "logs")),
            new DiagnosticsLogDirectory("manual-test", state),
            new DiagnosticsLogDirectory("instance", Path.Combine(instance, "logs")),
            new DiagnosticsLogDirectory("installation", Path.Combine(installation, "logs")),
            new DiagnosticsLogDirectory("machine", Path.Combine(programData ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SmartTrackV2", "logs")),
        };
    }

    public static bool IsLogName(string name) => LogName().IsMatch(name);

    public static bool IsPlainPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            for (var parent = Directory.Exists(full) ? full : Path.GetDirectoryName(full); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }
            return !File.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0;
        }
        catch
        {
            return false;
        }
    }

    // Captures the length before opening: a live append cannot extend this export indefinitely.
    private static string ReadText(string path, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[checked((int)length)];
        var used = 0;
        while (used < bytes.Length)
        {
            var read = stream.Read(bytes, used, bytes.Length - used);
            if (read == 0)
            {
                break;
            }
            used += read;
        }
        // BOM detection handles legacy PowerShell UTF-16 logs too. Raw text is never staged on disk.
        using var reader = new StreamReader(new MemoryStream(bytes, 0, used), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static DiagnosticsExport Export(DiagnosticsSnapshot snapshot, IReadOnlyList<DiagnosticsLogDirectory> directories,
        string state, string? desktop = null, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        snapshot.Values["PLC.EngineeringRecord"] = File.Exists(Path.Combine(state, "plc-engineering.json"))
            ? "present; see effective confirmation separately" : "not found or inaccessible";
        var notes = new List<string>(snapshot.Notes);
        var files = new List<(string Entry, FileInfo File)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories)
        {
            if (!Regex.IsMatch(directory.Label, @"\A[A-Za-z0-9-]+\z", RegexOptions.CultureInvariant))
            {
                throw new ArgumentException("Diagnostic directory label must be a simple name.");
            }
            if (!IsPlainPath(directory.Path))
            {
                notes.Add($"{directory.Label}: missing, inaccessible or linked directory; skipped.");
                continue;
            }
            try
            {
                foreach (var path in Directory.EnumerateFiles(directory.Path))
                {
                    if (!IsLogName(Path.GetFileName(path)) || !seen.Add(Path.GetFullPath(path)))
                    {
                        continue;
                    }
                    var entry = $"logs/{directory.Label}/{Path.GetFileName(path)}";
                    if (!IsPlainPath(path))
                    {
                        notes.Add($"{entry}: linked or inaccessible file; skipped.");
                        continue;
                    }
                    var file = new FileInfo(path);
                    if (file.LastWriteTimeUtc < now.UtcDateTime.AddDays(-7))
                    {
                        notes.Add($"{entry}: older than seven days; omitted.");
                        continue;
                    }
                    files.Add((entry, file));
                }
            }
            catch
            {
                notes.Add($"{directory.Label}: directory could not be read; skipped.");
            }
        }

        FileStream output;
        string destination;
        var filename = $"SmartTrack-diagnostics-{Environment.MachineName}-{now:yyyyMMdd-HHmmss}.zip";
        FileStream CreateOutput(string folder, out string path)
        {
            for (var suffix = 0; ; suffix++)
            {
                path = Path.Combine(folder, suffix == 0 ? filename : Path.GetFileNameWithoutExtension(filename) + $"-{suffix}.zip");
                try
                {
                    return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // Never overwrite an earlier diagnostic package.
                }
            }
        }
        try
        {
            output = CreateOutput(desktop ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), out destination);
        }
        catch
        {
            var fallback = Path.Combine(state, "diagnostics");
            Directory.CreateDirectory(fallback);
            output = CreateOutput(fallback, out destination);
            notes.Add("Desktop not writable; saved under the state directory diagnostics folder.");
        }

        var entries = new List<string>();
        try
        {
            using (output)
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            {
                long used = 0;
                foreach (var (entry, file) in files.OrderByDescending(f => f.File.LastWriteTimeUtc).ThenBy(f => f.Entry, StringComparer.Ordinal))
                {
                    long length;
                    byte[] bytes;
                    try
                    {
                        length = file.Length;
                        if (length > MaxLogBytes - used)
                        {
                            notes.Add($"{entry}: 50 MB log budget; omitted.");
                            continue;
                        }
                        var text = DiagnosticsRedactor.Redact(ReadText(file.FullName, length));
                        bytes = Encoding.UTF8.GetBytes(text);
                        if (bytes.LongLength > MaxLogBytes - used)
                        {
                            notes.Add($"{entry}: 50 MB sanitized log budget; omitted.");
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        notes.Add($"{entry}: unreadable or rotated during collection; skipped.");
                        continue;
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        notes.Add($"{entry}: sanitization time limit; omitted without copying raw text.");
                        continue;
                    }
                    // Destination errors fail the entire export rather than leaving a partly written entry.
                    var item = zip.CreateEntry(entry, CompressionLevel.Optimal);
                    using var target = item.Open();
                    target.Write(bytes);
                    used += Math.Max(length, bytes.LongLength);
                    entries.Add(entry);
                }
                var summary = zip.CreateEntry("summary.txt", CompressionLevel.Optimal);
                using var writer = new StreamWriter(summary.Open(), new UTF8Encoding(false));
                writer.Write(snapshot.Summary(now, notes));
                entries.Add("summary.txt");
            }
            return new DiagnosticsExport(destination, entries, notes);
        }
        catch
        {
            // Do not leave an incomplete archive that might be mistaken for a successful export.
            File.Delete(destination);
            throw;
        }
    }

    [GeneratedRegex(@"\A(?:client-[0-9]{8}-[0-9]{4,9}\.log|backend\.log(?:\.[0-9]+)?|launcher\.log|plc-manual-test\.log|machine-setup\.log|pgsql-setup\.log)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LogName();
}
