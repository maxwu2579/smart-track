using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmartTrack.ClientCore.Scanning;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.ClientCore.History;

public sealed record ExportColumn(string Source, string Header);
public sealed record ExportTemplateDefinition(Guid Id, Guid FactoryId, string Name, int UtcOffsetMinutes,
    string FileFormat, List<ExportColumn> Columns, int VersionNumber)
{
    public override string ToString() => Name;
}
public sealed record ExportTemplateSource(string Source, string NameKey, string DisplayName)
{
    public override string ToString() => Source;
}
public sealed record ExportTemplateDelete;

/// <summary>Presentation-only draft, independent of production and editable while scanning.</summary>
public sealed class ExportTemplateDraft
{
    public static readonly string[] CoreSources = ["recorded_at", "captured_at", "factory", "product", "product_name", "batch", "barcode", "camera_score", "camera_count", "score_threshold", "expected_count", "profile_version", "result", "reasons", "reject_status", "event_id"];
    /// <summary>The scan-time SAP snapshot (Leschaco): valid template columns, not in a new template by default.</summary>
    public static readonly string[] SapSources = ["sap_code", "dn_number", "customer", "carton_extra"];
    public string Name { get; set; } = "";
    public int UtcOffsetMinutes { get; set; } = 480;
    public string FileFormat { get; set; } = "xlsx";
    public List<ExportColumn> Columns { get; } = [];

    public void Move(int index, int direction)
    {
        var target = index + direction;
        if (index < 0 || target < 0 || index >= Columns.Count || target >= Columns.Count)
        {
            return;
        }
        (Columns[index], Columns[target]) = (Columns[target], Columns[index]);
    }

    public static string NameKey(string value) => new(value.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c).ToArray());

    public static bool ValidSource(string source)
    {
        if (CoreSources.Contains(source, StringComparer.Ordinal) || SapSources.Contains(source, StringComparer.Ordinal))
        {
            return true;
        }
        var split = source.Split(':', 2);
        if (split.Length != 2 || NameKey(split[1]) != split[1])
        {
            return false;
        }
        try
        {
            if (!split[1].IsNormalized(NormalizationForm.FormC))
            {
                return false;
            }
        }
        catch (ArgumentException)
        {
            return false;
        }
        return split[0] == "camera" ? CameraFieldRules.IsValidName(split[1])
            : split[0] == "fixed" && Regex.IsMatch(split[1], @"\A[A-Za-z\u3400-\u4dbf\u4e00-\u9fff][A-Za-z0-9_.\-\u3400-\u4dbf\u4e00-\u9fff]{0,31}\z", RegexOptions.CultureInvariant);
    }

    public static string? LabelProblem(string value, int maximum)
    {
        try
        {
            var normalized = value.Normalize(NormalizationForm.FormC);
            return normalized.EnumerateRunes().Count() is < 1 || normalized.EnumerateRunes().Count() > maximum
                || normalized != normalized.Trim() || normalized.Any(char.IsControl)
                ? $"Use 1-{maximum} characters without controls or surrounding whitespace." : null;
        }
        catch (ArgumentException)
        {
            return "Use valid Unicode text.";
        }
    }

    public string? Problem()
    {
        if (LabelProblem(Name, 64) is { } nameProblem)
        {
            return "Name: " + nameProblem;
        }
        if (NameKey(Name.Normalize()) == "standard")
        {
            return "Standard is reserved and cannot be edited.";
        }
        if (UtcOffsetMinutes is < -720 or > 840 || UtcOffsetMinutes % 15 != 0)
        {
            return "Choose a UTC offset from -12:00 to +14:00 in 15-minute steps.";
        }
        if (FileFormat is not ("xlsx" or "csv") || Columns.Count is < 1 or > 64)
        {
            return "Choose xlsx or csv and 1-64 columns.";
        }
        var headers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in Columns)
        {
            if (!ValidSource(column.Source) || LabelProblem(column.Header, 128) is not null)
            {
                return "Each column needs a valid source and a 1-128 character header.";
            }
            if (!headers.Add(column.Header.Normalize()))
            {
                return "Column headers must not be repeated. Sources may be repeated.";
            }
        }
        return null;
    }
}

public static class ExportTemplateSelection
{
    public static Guid? Read(Guid factory, string? directory = null)
    {
        try
        {
            return JsonSerializer.Deserialize<Guid?>(File.ReadAllText(Path.Combine(directory ?? ProfileSaveGuard.DefaultDirectory, $"export-template-{factory}.json")));
        }
        catch
        {
            return null;
        }
    }

    public static void Save(Guid factory, Guid? template, string? directory = null)
    {
        var folder = directory ?? ProfileSaveGuard.DefaultDirectory;
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(folder);
            temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(temporary, JsonSerializer.Serialize(template));
            File.Move(temporary, Path.Combine(folder, $"export-template-{factory}.json"), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Failure to remember a preference does not change an export or its selected template.
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
