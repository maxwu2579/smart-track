using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Scanning;
using SmartTrack.ClientCore.History;

namespace SmartTrack.ClientCore.Api;

/// <summary>
/// Transport to the backend's business endpoints: the station API (same-machine production, with the
/// station credential added by <see cref="StationCredentialHandler"/>) or, in development and test, the
/// internal Fake endpoints; and the configuration endpoints. Transport only: it decides nothing about a scan.
///
/// A request whose outcome is unknown is sent again a bounded number of times
/// with exactly the same bytes, so the same event ID and content. A refusal is
/// never retried. Nothing but an understood success answer is a success.
///
/// The exception is a request that creates a record under a new code (Factory,
/// Product, profile version, Batch): it is sent once. Sending it again after an
/// unknown outcome could answer "this code exists" for the caller's own record,
/// or add a second profile version, so the caller is told the outcome is unknown.
/// </summary>
public sealed class FakeScanApiClient(
    HttpClient httpClient,
    IOptions<ClientOptions> options,
    BackendLink link,
    ILogger<FakeScanApiClient> logger)
{
    public const string FakePath = "api/v1/internal/fake";

    /// <summary>The station API's scanning and dispatch routes (revision 0009).</summary>
    public const string StationPath = "api/v1";

    /// <summary>The error code of "this Product has no profile version" (HTTP 404).</summary>
    public const string ProfileNotConfigured = "barcode_profile_not_configured";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        // The backend writes decimal values as JSON strings.
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        // A null where the backend's model has a value is not an answer that is understood.
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper, allowIntegerValues: false) },
    };

    // Statuses that mean "refused, and nothing was written": retrying is pointless.
    private static readonly HashSet<HttpStatusCode> Refusals =
    [
        // 401: the station credential was refused; nothing was read or written.
        HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound,
        HttpStatusCode.MethodNotAllowed, HttpStatusCode.Conflict, HttpStatusCode.RequestEntityTooLarge,
        HttpStatusCode.UnprocessableEntity,
    ];

    private readonly ClientOptions _options = options.Value;

    public Task<ApiResult<List<ExportTemplateDefinition>>> GetExportTemplatesAsync(Guid factory, CancellationToken token) =>
        SendAsync<List<ExportTemplateDefinition>>(HttpMethod.Get, $"api/v1/factories/{factory}/export-templates", null, token);

    public Task<ApiResult<List<ExportTemplateSource>>> GetExportTemplateSourcesAsync(Guid factory, CancellationToken token) =>
        SendAsync<List<ExportTemplateSource>>(HttpMethod.Get, $"api/v1/factories/{factory}/export-template-sources", null, token);

    public Task<ApiResult<ExportTemplateDefinition>> SaveExportTemplateAsync(Guid factory, Guid? id, int? expectedVersion, ExportTemplateDraft draft, CancellationToken token)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = draft.Name, ["utc_offset_minutes"] = draft.UtcOffsetMinutes,
            ["file_format"] = draft.FileFormat, ["columns"] = draft.Columns,
        };
        if (id is not null)
        {
            body["expected_version"] = expectedVersion;
        }
        return SendAsync<ExportTemplateDefinition>(id is null ? HttpMethod.Post : HttpMethod.Put,
            id is null ? $"api/v1/factories/{factory}/export-templates" : $"api/v1/export-templates/{id}", JsonSerializer.SerializeToUtf8Bytes(body, Json), token, repeat: false);
    }

    public Task<ApiResult<ExportTemplateDelete>> DeleteExportTemplateAsync(Guid id, int version, CancellationToken token) =>
        SendAsync<ExportTemplateDelete>(HttpMethod.Delete, $"api/v1/export-templates/{id}?expected_version={version}", null, token, repeat: false);

    private string BusinessPath => _options.StationApiEnabled ? StationPath : FakePath;

    /// <summary>Waits between attempts. Replaceable so tests do not sleep.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public Task<ApiResult<ScanEventResponse>> SubmitScanAsync(
        ScanObservation observation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (HasUnpairedSurrogate(observation.Barcode))
        {
            // JSON cannot carry it, and the encoder would replace it silently:
            // the text sent would no longer be the text received. Nothing is sent.
            return Task.FromResult(new ApiResult<ScanEventResponse>(
                ApiOutcome.Refused, null, null, "unencodable_text",
                "The Barcode text cannot be transmitted unchanged. Nothing was sent.", 0));
        }

        // Serialised once: every attempt sends these same bytes.
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new ScanEventBody(
                observation.SourceEventId,
                observation.ProductId,
                observation.BatchId,
                observation.Barcode,
                observation.CameraScore,
                observation.CameraCount,
                observation.CapturedAt,
                // Only when there is something: a scan without a Camera line sends exactly
                // the Phase 1.1F body, so its fingerprint stays version 2.
                observation.CameraFields.Count > 0
                    ? [.. observation.CameraFields.Select(f => new CameraFieldBody(f.Position, f.Name, f.Value))]
                    : null,
                observation.CameraFieldIssues.Count > 0
                    ? [.. observation.CameraFieldIssues.Select(i => new CameraFieldIssueBody(i.Position, i.Name, i.Code))]
                    : null,
                // The station API only: whether a real camera read it. A synthetic scan is refused by a
                // production backend. The internal Fake endpoints do not take the member.
                _options.StationApiEnabled ? (observation.Synthetic ? "FAKE" : "CAMERA") : null,
                // Both the station API and the internal Fake endpoints take it (scan-time context, not content).
                observation.CartonExtra),
            Json);
        return SendAsync<ScanEventResponse>(HttpMethod.Post, $"{BusinessPath}/scan-events", body, cancellationToken);
    }

    public Task<ApiResult<HistorySettingResponse>> GetHistorySettingAsync(CancellationToken cancellationToken) =>
        SendAsync<HistorySettingResponse>(HttpMethod.Get, $"{BusinessPath}/history-setting", null, cancellationToken);

    public Task<ApiResult<DispatchStartResponse>> StartDispatchAsync(
        Guid sourceEventId, Guid attemptId, CancellationToken cancellationToken) =>
        SendAsync<DispatchStartResponse>(
            HttpMethod.Post,
            $"{BusinessPath}/reject-requests/{sourceEventId}/dispatch-start",
            JsonSerializer.SerializeToUtf8Bytes(new DispatchStartBody(attemptId), Json),
            cancellationToken);

    public Task<ApiResult<RejectRequestResponse>> ReportDispatchResultAsync(
        Guid sourceEventId, Guid attemptId, DispatchReport outcome, CancellationToken cancellationToken) =>
        SendAsync<RejectRequestResponse>(
            HttpMethod.Post,
            $"{BusinessPath}/reject-requests/{sourceEventId}/dispatch-result",
            JsonSerializer.SerializeToUtf8Bytes(new DispatchResultBody(attemptId, outcome), Json),
            cancellationToken);

    /// <summary>One page of warnings. Reading only: nothing is dispatched or changed.</summary>
    public Task<ApiResult<RejectWarningsPage>> GetWarningsAsync(
        int limit, string? cursor, CancellationToken cancellationToken)
    {
        var path = $"{BusinessPath}/reject-requests/warnings?limit={limit.ToString(CultureInfo.InvariantCulture)}";
        if (cursor is not null)
        {
            path += $"&cursor={Uri.EscapeDataString(cursor)}";
        }

        return SendAsync<RejectWarningsPage>(HttpMethod.Get, path, null, cancellationToken);
    }

    public Task<ApiResult<ItemList<FactoryResponse>>> GetFactoriesAsync(CancellationToken cancellationToken) =>
        SendListAsync<FactoryResponse>("api/v1/factories", cancellationToken);

    public Task<ApiResult<ItemList<ProductResponse>>> GetProductsAsync(
        Guid factoryId, CancellationToken cancellationToken) =>
        SendListAsync<ProductResponse>($"api/v1/factories/{factoryId}/products", cancellationToken);

    public Task<ApiResult<ItemList<BatchResponse>>> GetBatchesAsync(
        Guid factoryId, CancellationToken cancellationToken) =>
        SendListAsync<BatchResponse>($"api/v1/factories/{factoryId}/batches", cancellationToken);

    // --- configuration (existing backend endpoints; Phase 1.1F) ----------------

    public Task<ApiResult<FactoryResponse>> CreateFactoryAsync(
        string code, string name, CancellationToken cancellationToken) =>
        CreateAsync<FactoryResponse>("api/v1/factories", new CodeAndNameBody(code, name), cancellationToken);

    public Task<ApiResult<ProductResponse>> CreateProductAsync(
        Guid factoryId, string code, string name, CancellationToken cancellationToken) =>
        CreateAsync<ProductResponse>(
            $"api/v1/factories/{factoryId}/products", new CodeAndNameBody(code, name), cancellationToken);

    public Task<ApiResult<BatchResponse>> CreateBatchAsync(
        Guid factoryId, string code, CancellationToken cancellationToken) =>
        CreateAsync<BatchResponse>($"api/v1/factories/{factoryId}/batches", new CodeBody(code), cancellationToken);

    /// <summary>
    /// The profile version in force. A Product without one is a refusal with the
    /// error code <see cref="ProfileNotConfigured"/>; no default is ever returned.
    /// </summary>
    public Task<ApiResult<BarcodeProfileVersionResponse>> GetCurrentProfileAsync(
        Guid productId, CancellationToken cancellationToken) =>
        SendAsync<BarcodeProfileVersionResponse>(
            HttpMethod.Get, $"api/v1/products/{productId}/barcode-profile", null, cancellationToken);

    public Task<ApiResult<ItemList<BarcodeProfileVersionResponse>>> GetProfileVersionsAsync(
        Guid productId, CancellationToken cancellationToken) =>
        SendListAsync<BarcodeProfileVersionResponse>(
            $"api/v1/products/{productId}/barcode-profile-versions", cancellationToken);

    /// <summary>
    /// Adds the next profile version. The two limits are sent as typed; whether
    /// they are acceptable is the backend's decision. No format rule exists yet,
    /// so the format is the empty object the backend requires.
    /// </summary>
    public Task<ApiResult<BarcodeProfileVersionResponse>> CreateProfileVersionAsync(
        Guid productId, decimal minCameraScore, int expectedCameraCount, CancellationToken cancellationToken) =>
        CreateAsync<BarcodeProfileVersionResponse>(
            $"api/v1/products/{productId}/barcode-profile-versions",
            new ProfileVersionBody(minCameraScore, expectedCameraCount, []),
            cancellationToken);

    /// <summary>Creates the association or confirms that it exists. Safe to repeat.</summary>
    public Task<ApiResult<BatchProductResponse>> AssociateProductWithBatchAsync(
        Guid batchId, Guid productId, CancellationToken cancellationToken) =>
        SendAsync<BatchProductResponse>(
            HttpMethod.Put, $"api/v1/batches/{batchId}/products/{productId}", null, cancellationToken);

    public Task<ApiResult<ItemList<ProductResponse>>> GetBatchProductsAsync(
        Guid batchId, CancellationToken cancellationToken) =>
        SendListAsync<ProductResponse>($"api/v1/batches/{batchId}/products", cancellationToken);

    // --- History (Phase 1.1G-M3-2): read only ----------------------------------------

    /// <summary>
    /// One page of recorded scans (GET /api/v1/history/scans). A read: retried on an unknown
    /// outcome like every GET. The path holds the filters, so only its route template is ever
    /// logged (never a Barcode).
    /// </summary>
    public Task<ApiResult<HistoryPageView>> GetHistoryAsync(
        History.HistoryQuery query, string? cursor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return SendAsync<HistoryPageView>(HttpMethod.Get, query.Path(cursor), null, cancellationToken);
    }

    // --- operator fixed fields (Phase 1.1G-M2) ------------------------------------

    public Task<ApiResult<ItemList<CustomFieldResponse>>> GetCustomFieldsAsync(
        Guid factoryId, CancellationToken cancellationToken) =>
        SendListAsync<CustomFieldResponse>($"api/v1/factories/{factoryId}/custom-fields", cancellationToken);

    /// <summary>Creates a fixed field. Sent once: after an unknown outcome the caller reloads the list.</summary>
    public Task<ApiResult<CustomFieldResponse>> CreateCustomFieldAsync(
        Guid factoryId, string scope, Guid targetId, string name, string value, CancellationToken cancellationToken) =>
        CreateAsync<CustomFieldResponse>(
            $"api/v1/factories/{factoryId}/custom-fields", new CustomFieldBody(scope, targetId, name, value), cancellationToken);

    /// <summary>
    /// Writes the next version of a fixed field, made from <paramref name="expectedVersion"/>.
    /// Sent once; a repeat would be refused as stale (409) by the backend anyway.
    /// </summary>
    public Task<ApiResult<CustomFieldResponse>> ChangeCustomFieldAsync(
        Guid fieldId, int expectedVersion, string name, string value, bool enabled, CancellationToken cancellationToken) =>
        CreateAsync<CustomFieldResponse>(
            $"api/v1/custom-fields/{fieldId}/versions",
            new CustomFieldChangeBody(expectedVersion, name, value, enabled), cancellationToken);

    /// <summary>Every stored version of a fixed field, oldest first (read only).</summary>
    public Task<ApiResult<ItemList<CustomFieldVersionResponse>>> GetCustomFieldVersionsAsync(
        Guid fieldId, CancellationToken cancellationToken) =>
        SendListAsync<CustomFieldVersionResponse>($"api/v1/custom-fields/{fieldId}/versions", cancellationToken);

    public Task<ApiResult<ItemList<EffectiveFieldResponse>>> GetEffectiveFieldsAsync(
        Guid productId, Guid? batchId, CancellationToken cancellationToken) =>
        SendListAsync<EffectiveFieldResponse>(
            batchId is { } batch
                ? $"api/v1/products/{productId}/effective-fields?batch_id={batch}"
                : $"api/v1/products/{productId}/effective-fields",
            cancellationToken);

    private Task<ApiResult<T>> CreateAsync<T>(string path, object body, CancellationToken cancellationToken)
        where T : class =>
        SendAsync<T>(
            HttpMethod.Post, path, JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), Json),
            cancellationToken, repeat: false);

    private async Task<ApiResult<ItemList<T>>> SendListAsync<T>(string path, CancellationToken cancellationToken)
    {
        var result = await SendAsync<List<T>>(HttpMethod.Get, path, null, cancellationToken);
        return new(
            result.Outcome,
            result.Value is null ? null : new ItemList<T>(result.Value),
            result.StatusCode,
            result.ErrorCode,
            result.Message,
            result.Attempts);
    }

    private async Task<ApiResult<T>> SendAsync<T>(
        HttpMethod method, string path, byte[]? body, CancellationToken cancellationToken, bool repeat = true)
        where T : class
    {
        if (!_options.BusinessApiEnabled)
        {
            return new(
                ApiOutcome.Refused, null, null, "business_api_not_configured",
                "No backend business connection is configured (no station credential). Nothing was sent.", 0);
        }

        var attempts = repeat ? 1 + Math.Max(0, _options.HttpRetryCount) : 1;
        var result = await SendOnceAsync<T>(method, path, body, 1, cancellationToken);
        for (var attempt = 2; attempt <= attempts && result.Outcome == ApiOutcome.Unknown; attempt++)
        {
            await Delay(TimeSpan.FromMilliseconds(_options.HttpRetryDelayMilliseconds), cancellationToken);
            result = await SendOnceAsync<T>(method, path, body, attempt, cancellationToken);
        }

        return result;
    }

    private async Task<ApiResult<T>> SendOnceAsync<T>(
        HttpMethod method, string path, byte[]? body, int attempt, CancellationToken cancellationToken)
        where T : class
    {
        var correlationId = Guid.NewGuid().ToString();
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(BackendHealthClient.CorrelationIdHeader, correlationId);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
        }

        // Logs name the route template, never the path: IDs in it are not needed
        // here, and no Barcode is ever logged.
        var route = RouteOf(path);
        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            var status = (int)response.StatusCode;
            var text = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                if (status == 204 && typeof(T) == typeof(ExportTemplateDelete))
                {
                    link.Report(true, null);
                    return new(ApiOutcome.Confirmed, (T)(object)new ExportTemplateDelete(), status, null, "OK", attempt);
                }
                var value = Parse<T>(text);
                if (value is null)
                {
                    logger.LogWarning(
                        "Backend answer was not understood. Route={Route} Status={Status} Attempt={Attempt} CorrelationId={CorrelationId}",
                        route, status, attempt, correlationId);
                    link.Report(true, "Backend returned a response that was not understood.");
                    return new(
                        ApiOutcome.Unknown, null, status, null,
                        "Backend returned a response that was not understood.", attempt);
                }

                link.Report(true, null);
                return new(ApiOutcome.Confirmed, value, status, null, "OK", attempt);
            }

            var error = Parse<ErrorBody>(text);
            var message = Describe(status, error);
            logger.LogWarning(
                "Backend returned an error. Route={Route} Status={Status} ErrorCode={ErrorCode} Attempt={Attempt} CorrelationId={CorrelationId}",
                route, status, error?.ErrorCode, attempt, correlationId);
            link.Report(true, message);
            return new(
                Refusals.Contains(response.StatusCode) ? ApiOutcome.Refused : ApiOutcome.Unknown,
                null, status, error?.ErrorCode, message, attempt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            // Only the exception type is logged: messages can contain host names and URLs.
            logger.LogWarning(
                "Backend request failed ({ExceptionType}). Route={Route} Attempt={Attempt} CorrelationId={CorrelationId}",
                ex.GetType().Name, route, attempt, correlationId);
            var message = ex is OperationCanceledException
                ? "Backend did not respond in time."
                : "Backend is not reachable.";
            link.Report(false, message);
            return new(ApiOutcome.Unknown, null, null, null, message, attempt);
        }
    }

    private static T? Parse<T>(string text)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(text, Json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    // The backend's messages are fixed text and its validation details name a
    // field and a rule, never the rejected value.
    private static string Describe(int status, ErrorBody? error)
    {
        if (error?.ErrorCode is null)
        {
            return $"Backend returned HTTP {status}.";
        }

        var text = $"HTTP {status} {error.ErrorCode}: {error.Message}";
        if (error.Details is { Count: > 0 })
        {
            text += " " + string.Join("; ", error.Details.Take(5).Select(d => $"{d.Field}: {d.Message}"));
        }

        return text;
    }

    private static bool HasUnpairedSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static string RouteOf(string path)
    {
        var withoutQuery = path.Split('?')[0];
        return string.Join('/', withoutQuery.Split('/').Select(part => Guid.TryParse(part, out _) ? "{id}" : part));
    }

    private sealed record ScanEventBody(
        Guid SourceEventId,
        Guid ProductId,
        Guid? BatchId,
        string Barcode,
        [property: JsonConverter(typeof(DecimalTextConverter))] decimal CameraScore,
        int CameraCount,
        DateTimeOffset CapturedAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<CameraFieldBody>? CameraFields,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<CameraFieldIssueBody>? CameraFieldIssues,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? ScanSource,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? CartonExtra);

    private sealed record CameraFieldBody(int Position, string Name, string Value);

    // The name member is always written, null included: the backend requires it.
    private sealed record CameraFieldIssueBody(int Position, string? Name, string Code);

    private sealed record DispatchStartBody(Guid AttemptId);

    private sealed record CustomFieldBody(string Scope, Guid TargetId, string Name, string Value);

    private sealed record CustomFieldChangeBody(int ExpectedVersion, string Name, string Value, bool Enabled);

    private sealed record CodeAndNameBody(string Code, string Name);

    private sealed record CodeBody(string Code);

    private sealed record ProfileVersionBody(
        [property: JsonConverter(typeof(DecimalTextConverter))] decimal MinCameraScore,
        int ExpectedCameraCount,
        Dictionary<string, string> BarcodeFormat);

    /// <summary>
    /// Writes a decimal as a JSON string with its scale exactly as held: 85.50 is sent as "85.50",
    /// 30 as "30", never in exponent notation. A JSON number would be read by the backend into a
    /// value without its trailing zeros (85.5); the backend's decimal fields accept the string form
    /// and keep it. Used only for camera_score and min_camera_score; other numbers stay numbers.
    /// </summary>
    internal sealed class DecimalTextConverter : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String
                ? decimal.Parse(reader.GetString()!, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)
                : reader.GetDecimal();

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
    }

    private sealed record DispatchResultBody(Guid AttemptId, DispatchReport Outcome);

    private sealed record ErrorBody
    {
        public string? ErrorCode { get; init; }
        public string? Message { get; init; }
        public List<ErrorDetailBody>? Details { get; init; }
    }

    private sealed record ErrorDetailBody(string? Field, string? Message);
}
