using System.Text.Json;

namespace SmartTrack.ClientCore.History;

public static class ExportBlankNotice
{
    public static string? Parse(string? encoded)
    {
        if (encoded is null || encoded.Length > 65536)
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(Uri.UnescapeDataString(encoded));
            var columns = document.RootElement.GetProperty("columns");
            var more = document.RootElement.GetProperty("more").GetInt32();
            if (columns.ValueKind != JsonValueKind.Array || columns.GetArrayLength() > 10 || more < 0)
            {
                return null;
            }
            var parts = new List<string>();
            foreach (var column in columns.EnumerateArray())
            {
                var header = column.GetProperty("header").GetString();
                var count = column.GetProperty("blank").GetInt64();
                if (header is null || header.Length > 256 || header.Any(char.IsControl) || count < 1)
                {
                    return null;
                }
                parts.Add($"{header} {count:N0}");
            }
            if (more > 0)
            {
                parts.Add($"and {more} more column(s)");
            }
            return parts.Count == 0 ? null : "Blank cells: " + string.Join(", ", parts) + ".";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or UriFormatException)
        {
            // An advisory header never turns a successfully saved file into a failure.
            return null;
        }
    }
}
