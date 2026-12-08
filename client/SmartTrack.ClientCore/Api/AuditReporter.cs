using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Api;

/// <summary>Bounded, best-effort operation reporting, never awaited by production controls.</summary>
public sealed class AuditReporter : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly Regex Field = new(@"\A[A-Za-z][A-Za-z0-9_.]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex TokenLike = new(@"(?<![A-Za-z0-9_-])(?:stv2s_)?[A-Za-z0-9_-]{43}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Areas = new(StringComparer.Ordinal) { "camera", "plc", "plc_engineering", "image_preview", "machine" };
    private readonly Channel<Report> _queue = Channel.CreateBounded<Report>(new BoundedChannelOptions(100)
    {
        FullMode = BoundedChannelFullMode.Wait, SingleReader = true, AllowSynchronousContinuations = false,
    });
    private readonly CancellationTokenSource _stop = new();
    private readonly HttpClient _http;
    private readonly ILogger<AuditReporter> _logger;
    private readonly bool _enabled;
    private readonly Task _worker;
    private int _disposed;
    private sealed record Report(Guid FactoryId, string Action, Dictionary<string, object> Details);

    public AuditReporter(HttpClient http, IOptions<ClientOptions> options, ILogger<AuditReporter> logger)
    {
        _http = http;
        _enabled = options.Value.BusinessApiEnabled;
        _logger = logger;
        _worker = Task.Run(SendLoopAsync);
    }

    public void ReportProductionStarted(Guid factoryId, string? productCode, string? batchCode, int session) =>
        Production(factoryId, "production_started", productCode, batchCode, session);
    public void ReportProductionStopped(Guid factoryId, string? productCode, string? batchCode, int session) =>
        Production(factoryId, "production_stopped", productCode, batchCode, session);

    public void ReportProductSwitched(Guid factoryId, string fromProductCode, string toProductCode,
        string? batchCode, bool unlocked)
    {
        if (!_enabled) return;
        const string action = "product_switched";
        try
        {
            if (string.IsNullOrEmpty(fromProductCode) || string.IsNullOrEmpty(toProductCode)
                || !ValidCode(fromProductCode) || !ValidCode(toProductCode) || !ValidCode(batchCode))
            {
                Warn(action, null);
                return;
            }
            var details = new Dictionary<string, object>
            {
                ["from_product_code"] = fromProductCode,
                ["to_product_code"] = toProductCode,
                ["unlocked"] = unlocked,
            };
            if (!string.IsNullOrEmpty(batchCode)) details["batch_code"] = batchCode;
            Enqueue(new(factoryId, action, details));
        }
        catch (Exception) { Warn(action, null); }
    }

    private void Production(Guid factoryId, string action, string? productCode, string? batchCode, int session)
    {
        if (!_enabled) return;
        try
        {
            if (session < 0 || !ValidCode(productCode) || !ValidCode(batchCode)) { Warn(action, null); return; }
            var details = new Dictionary<string, object> { ["session"] = session };
            if (!string.IsNullOrEmpty(productCode)) details["product_code"] = productCode;
            if (!string.IsNullOrEmpty(batchCode)) details["batch_code"] = batchCode;
            Enqueue(new(factoryId, action, details));
        }
        catch (Exception) { Warn(action, null); }
    }

    public void ReportSettingsChanged(Guid factoryId, string area, IEnumerable<string> fieldNames)
    {
        if (!_enabled) return;
        const string action = "settings_changed";
        try
        {
            if (!Areas.Contains(area) || fieldNames is null) { Warn(action, null); return; }
            var fields = new List<string>();
            var length = 0;
            foreach (var name in fieldNames)
            {
                if (name is null || !Field.IsMatch(name) || TokenLike.IsMatch(name)) { Warn(action, null); return; }
                length += name.Length + (fields.Count == 0 ? 0 : 1);
                if (length > 300) { Warn(action, null); return; }
                fields.Add(name);
            }
            var details = new Dictionary<string, object> { ["area"] = area };
            if (fields.Count > 0) details["fields"] = string.Join(",", fields);
            Enqueue(new(factoryId, action, details));
        }
        catch (Exception) { Warn(action, null); }
    }

    private static readonly HashSet<string> MachineOperations = new(StringComparer.Ordinal) { "press", "on", "off", "set", "reset", "recipe", "test_write", "test_press", "hold", "release", "lock" };

    /// <summary>
    /// One write of the Machine page or the write test: the PLC address, the operation, the number written when there
    /// is one, whether it was done, and whether the values were simulated. Never a name typed in a profile.
    /// </summary>
    public void ReportMachineWrite(Guid factoryId, string address, string operation, long? value, bool done, bool simulated)
    {
        if (!_enabled) return;
        const string action = "machine_write";
        try
        {
            if (Machine.MachineAddress.Parse(address) is not { } parsed || parsed.Text != address || !MachineOperations.Contains(operation))
            {
                Warn(action, null);
                return;
            }
            var details = new Dictionary<string, object>
            {
                ["address"] = address, ["operation"] = operation, ["result"] = done ? "done" : "failed", ["simulated"] = simulated,
            };
            if (value is { } number) details["value"] = number;
            Enqueue(new(factoryId, action, details));
        }
        catch (Exception) { Warn(action, null); }
    }

    private static bool ValidCode(string? value)
    {
        if (string.IsNullOrEmpty(value)) return true;
        if (value != value.Trim() || !value.IsNormalized(NormalizationForm.FormC) || TokenLike.IsMatch(value)
            || value.EnumerateRunes().Count() > 64) return false;
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.Surrogate or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        }
        return true;
    }

    private void Enqueue(Report report)
    {
        if (!_queue.Writer.TryWrite(report)) Warn(report.Action, null);
    }
    private void Warn(string action, int? status)
    {
        try { _logger.LogWarning("Audit report failed. Action={Action} Status={Status}", action, status); }
        catch (Exception) { /* Logging must not affect production. */ }
    }
    private async Task SendLoopAsync()
    {
        try
        {
            await foreach (var report in _queue.Reader.ReadAllAsync(_stop.Token))
            {
                try
                {
                    using var response = await _http.PostAsJsonAsync("api/v1/audit-events", report, Json, _stop.Token);
                    if (!response.IsSuccessStatusCode) Warn(report.Action, (int)response.StatusCode);
                }
                catch (Exception) { Warn(report.Action, null); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Background failure never reaches production. */ }
    }
    /// <summary>Drain for at most two seconds, then cancel any pending request.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
        try { if (!_worker.Wait(TimeSpan.FromSeconds(2))) _stop.Cancel(); }
        catch (Exception) { _stop.Cancel(); }
    }
}
