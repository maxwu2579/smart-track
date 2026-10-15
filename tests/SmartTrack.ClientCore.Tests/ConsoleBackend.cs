using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// A stub of the backend's configuration endpoints (Factory, Product, profile
/// versions, Batch, association), written the way the real ones answer, in front
/// of <see cref="StatefulBackend"/> for scans and dispatch. In memory; opens no
/// connection. A scan answer names the profile version of its Product, as the
/// real backend does.
/// </summary>
internal sealed class ConsoleBackend : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<SentRequest> _requests = [];
    private readonly List<Row> _factories = [];
    private readonly List<Row> _products = [];
    private readonly List<Row> _batches = [];
    private readonly Dictionary<Guid, List<Version>> _profiles = [];
    private readonly HashSet<(Guid Batch, Guid Product)> _associations = [];
    private readonly List<CustomFieldRow> _customFields = [];

    public StatefulBackend Scans { get; } = new();

    /// <summary>Awaited before a request is answered. May delay it or throw to lose it.</summary>
    public Func<SentRequest, Task>? Before { get; set; }

    /// <summary>
    /// Awaited after the answer was produced and before it is delivered: the
    /// backend's state at that moment is what the late answer carries. May throw
    /// to lose an answer whose work was done.
    /// </summary>
    public Func<SentRequest, Task>? After { get; set; }

    /// <summary>When set, no request gets an answer.</summary>
    public bool Offline { get; set; }

    /// <summary>
    /// History OFF, as the backend answers it: no History row, so no extra Camera
    /// fields or issues are kept or echoed (Phase 1.1G-M1, owner decision D6).
    /// </summary>
    public bool HistoryOff { get; set; }

    public IReadOnlyList<SentRequest> Requests
    {
        get { lock (_gate) { return _requests.ToArray(); } }
    }

    public IReadOnlyList<SentRequest> To(HttpMethod method, string pathEnd) =>
        [.. Requests.Where(request => request.Is(method, pathEnd))];

    public IReadOnlyList<SentRequest> Writes => [.. Requests.Where(request => request.Method != HttpMethod.Get)];

    // --- arranging state directly -------------------------------------------------

    public Guid AddFactory(string code)
    {
        lock (_gate)
        {
            var row = new Row(Guid.NewGuid(), null, code, $"Synthetic factory {code}");
            _factories.Add(row);
            return row.Id;
        }
    }

    public Guid AddProduct(Guid factoryId, string code, string? minimumScore = "50", int expectedCount = 12)
    {
        lock (_gate)
        {
            var row = new Row(Guid.NewGuid(), factoryId, code, $"Synthetic product {code}");
            _products.Add(row);
            if (minimumScore is not null)
            {
                AddVersion(row.Id, minimumScore, expectedCount);
            }

            return row.Id;
        }
    }

    public Guid AddBatch(Guid factoryId, string code)
    {
        lock (_gate)
        {
            var row = new Row(Guid.NewGuid(), factoryId, code, "");
            _batches.Add(row);
            return row.Id;
        }
    }

    public Guid AddCustomField(Guid factoryId, string scope, Guid targetId, string name, string value, bool enabled = true)
    {
        lock (_gate)
        {
            var row = new CustomFieldRow(Guid.NewGuid(), factoryId, scope, targetId, name, value, enabled, 1);
            _customFields.Add(row);
            return row.Id;
        }
    }

    public void ChangeCustomFieldExternally(Guid fieldId, string name, string value, bool? enabled = null)
    {
        lock (_gate)
        {
            var index = _customFields.FindIndex(field => field.Id == fieldId);
            if (index < 0)
            {
                throw new ArgumentException("Unknown synthetic custom field.", nameof(fieldId));
            }

            var current = _customFields[index];
            _customFields[index] = current with
            {
                Name = name,
                Value = value,
                Enabled = enabled ?? current.Enabled,
                VersionNumber = current.VersionNumber + 1,
            };
        }
    }

    public void RemoveCustomField(Guid fieldId)
    {
        lock (_gate)
        {
            _customFields.RemoveAll(field => field.Id == fieldId);
        }
    }

    /// <summary>A new profile version saved by "someone else".</summary>
    public Guid AddVersion(Guid productId, string minimumScore, int expectedCount)
    {
        lock (_gate)
        {
            var versions = _profiles.TryGetValue(productId, out var known) ? known : _profiles[productId] = [];
            var version = new Version(Guid.NewGuid(), versions.Count + 1, minimumScore, expectedCount);
            versions.Add(version);
            return version.Id;
        }
    }

    /// <summary>Makes a Batch belong to another Factory, as if the client's list were out of date.</summary>
    public void MoveBatch(Guid batchId, Guid factoryId)
    {
        lock (_gate)
        {
            var index = _batches.FindIndex(batch => batch.Id == batchId);
            _batches[index] = _batches[index] with { Parent = factoryId };
        }
    }

    public bool IsAssociated(Guid batchId, Guid productId)
    {
        lock (_gate) { return _associations.Contains((batchId, productId)); }
    }

    public int VersionCount(Guid productId)
    {
        lock (_gate) { return _profiles.TryGetValue(productId, out var versions) ? versions.Count : 0; }
    }

    // --- answering ------------------------------------------------------------------

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var sent = new SentRequest(request.Method, request.RequestUri!.PathAndQuery, body);
        lock (_gate)
        {
            _requests.Add(sent);
        }

        if (Offline)
        {
            throw new HttpRequestException("synthetic: backend not reachable");
        }

        if (Before is { } before)
        {
            await before(sent);
        }

        HttpResponseMessage response;
        lock (_gate)
        {
            response = Respond(sent);
        }

        if (After is { } after)
        {
            await after(sent);
        }

        return response;
    }

    private HttpResponseMessage Respond(SentRequest request)
    {
        var parts = request.Path.Trim('/').Split('/');
        if (parts.Length < 3 || parts[0] != "api" || parts[1] != "v1")
        {
            return NotFound();
        }

        if (parts[2] == "internal")
        {
            return Scan(request);
        }

        var segments = parts[2..];
        var post = request.Method == HttpMethod.Post;
        var get = request.Method == HttpMethod.Get;
        switch (segments)
        {
            case ["factories"] when get:
                return Ok(_factories.OrderBy(f => f.Code, StringComparer.Ordinal).Select(Factory));
            case ["factories"] when post:
                return Create(request, _factories, null, withName: true, Factory);
            case ["factories", var id, "products"] when Guid.TryParse(id, out var factoryId):
                if (_factories.All(f => f.Id != factoryId))
                {
                    return NotFound();
                }

                return get
                    ? Ok(_products.Where(p => p.Parent == factoryId).OrderBy(p => p.Code, StringComparer.Ordinal).Select(Product))
                    : post ? Create(request, _products, factoryId, withName: true, Product) : NotFound();
            case ["factories", var id, "batches"] when Guid.TryParse(id, out var factoryId):
                if (_factories.All(f => f.Id != factoryId))
                {
                    return NotFound();
                }

                return get
                    ? Ok(_batches.Where(b => b.Parent == factoryId).OrderBy(b => b.Code, StringComparer.Ordinal).Select(Batch))
                    : post ? Create(request, _batches, factoryId, withName: false, Batch) : NotFound();
            case ["factories", var id, "custom-fields"] when get && Guid.TryParse(id, out var customFieldFactoryId):
                return _factories.All(factory => factory.Id != customFieldFactoryId)
                    ? NotFound()
                    : Ok(_customFields.Where(field => field.FactoryId == customFieldFactoryId)
                        .OrderBy(field => field.Name, StringComparer.Ordinal).Select(CustomField));
            case ["custom-fields", var fieldId, "versions"]
                when post && Guid.TryParse(fieldId, out var customFieldId):
                return ChangeCustomField(request, customFieldId);
            case ["products", var id, "barcode-profile"] when get && Guid.TryParse(id, out var productId):
                if (_products.All(p => p.Id != productId))
                {
                    return NotFound();
                }

                return _profiles.TryGetValue(productId, out var current) && current.Count > 0
                    ? Ok(Profile(productId, current[^1]))
                    : BackendJson.Error(404, "barcode_profile_not_configured", "The product has no barcode profile.");
            case ["products", var id, "barcode-profile-versions"] when Guid.TryParse(id, out var productId):
                if (_products.All(p => p.Id != productId))
                {
                    return NotFound();
                }

                var versions = _profiles.TryGetValue(productId, out var known) ? known : _profiles[productId] = [];
                return get ? Ok(versions.Select(v => Profile(productId, v))) : post ? CreateVersion(request, productId, versions) : NotFound();
            case ["batches", var batch, "products", var product]
                when request.Method == HttpMethod.Put && Guid.TryParse(batch, out var batchId) && Guid.TryParse(product, out var productId):
                if (_batches.FirstOrDefault(b => b.Id == batchId) is not { } batchRow
                    || _products.FirstOrDefault(p => p.Id == productId) is not { } productRow)
                {
                    return NotFound();
                }

                if (batchRow.Parent != productRow.Parent)
                {
                    return BackendJson.Error(
                        409, "product_factory_mismatch", "The product belongs to a different factory than the batch.");
                }

                var created = _associations.Add((batchId, productId));
                return Json(created ? 201 : 200, new { batch_id = batchId, product_id = productId, created_at = Now });
            case ["batches", var batch, "products"] when get && Guid.TryParse(batch, out var batchId):
                return Ok(_products.Where(p => _associations.Contains((batchId, p.Id))).OrderBy(p => p.Code, StringComparer.Ordinal).Select(Product));
            default:
                return NotFound();
        }
    }

    private HttpResponseMessage Scan(SentRequest request)
    {
        var response = Scans.Respond(request);
        if (!request.Is(HttpMethod.Post, "/scan-events") || !response.IsSuccessStatusCode)
        {
            return response;
        }

        // The answer names the profile version in force for the scan's Product.
        var productId = request.Json.GetProperty("product_id").GetGuid();
        if (!_profiles.TryGetValue(productId, out var versions) || versions.Count == 0)
        {
            return response;
        }

        var answer = JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
        if (HistoryOff)
        {
            answer["history_recorded"] = false;
            answer["traceability_recorded"] = false;
            answer["camera_fields"] = null;
            answer["camera_field_issues"] = null;
        }

        answer["profile_version_id"] = versions[^1].Id.ToString();
        answer["min_camera_score"] = versions[^1].MinimumScore;
        answer["expected_camera_count"] = versions[^1].ExpectedCount;
        return BackendJson.Response(response.StatusCode, answer.ToJsonString());
    }

    private HttpResponseMessage Create(
        SentRequest request, List<Row> rows, Guid? parent, bool withName, Func<Row, object> shape)
    {
        var code = request.Json.TryGetProperty("code", out var codeValue) ? codeValue.GetString() ?? "" : "";
        var name = withName && request.Json.TryGetProperty("name", out var nameValue) ? nameValue.GetString() ?? "" : "";
        if (code.Trim().Length == 0 || code != code.Trim() || code.Length > 64)
        {
            return Invalid("body.code", code.Trim().Length == 0 ? "must not be empty" : "must not start or end with whitespace");
        }

        if (withName && name.Trim().Length == 0)
        {
            return Invalid("body.name", "must not be empty");
        }

        if (rows.Any(row => row.Parent == parent && row.Code == code))
        {
            return BackendJson.Error(409, "conflict", "A record with this code already exists.");
        }

        var created = new Row(Guid.NewGuid(), parent, code, name);
        rows.Add(created);
        return Json(201, shape(created));
    }

    private HttpResponseMessage CreateVersion(SentRequest request, Guid productId, List<Version> versions)
    {
        var body = request.Json;
        if (!body.TryGetProperty("barcode_format", out var format) || format.ValueKind != JsonValueKind.Object)
        {
            return Invalid("body.barcode_format", "Field required");
        }

        var count = body.GetProperty("expected_camera_count").GetInt32();
        if (count < 1)
        {
            return Invalid("body.expected_camera_count", "must be between 1 and 2147483647");
        }

        var version = new Version(
            Guid.NewGuid(), versions.Count + 1, body.GetProperty("min_camera_score").GetRawText().Trim('"'), count);
        versions.Add(version);
        return Json(201, Profile(productId, version));
    }

    private HttpResponseMessage ChangeCustomField(SentRequest request, Guid fieldId)
    {
        var index = _customFields.FindIndex(field => field.Id == fieldId);
        if (index < 0)
        {
            return NotFound();
        }

        var current = _customFields[index];
        var body = request.Json;
        var expected = body.GetProperty("expected_version").GetInt32();
        if (expected != current.VersionNumber)
        {
            return BackendJson.Error(409, "stale_version", "The field changed after the version in this request.");
        }

        var name = body.GetProperty("name").GetString() ?? "";
        var value = body.GetProperty("value").GetString() ?? "";
        var enabled = body.GetProperty("enabled").GetBoolean();
        if (name == current.Name && value == current.Value && enabled == current.Enabled)
        {
            return Json(200, CustomField(current));
        }

        var changed = current with
        {
            Name = name,
            Value = value,
            Enabled = enabled,
            VersionNumber = current.VersionNumber + 1,
        };
        _customFields[index] = changed;
        return Json(201, CustomField(changed));
    }

    private static string Now => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    private static object Factory(Row row) => new { id = row.Id, code = row.Code, name = row.Name, created_at = Now };

    private static object Product(Row row) =>
        new { id = row.Id, factory_id = row.Parent, code = row.Code, name = row.Name, created_at = Now };

    private static object Batch(Row row) => new { id = row.Id, factory_id = row.Parent, code = row.Code, created_at = Now };

    private static object CustomField(CustomFieldRow field) => new
    {
        id = field.Id,
        factory_id = field.FactoryId,
        scope = field.Scope,
        target_id = field.TargetId,
        product_id = field.Scope == "PRODUCT" ? field.TargetId : (Guid?)null,
        batch_id = field.Scope == "BATCH" ? field.TargetId : (Guid?)null,
        name = field.Name,
        value = field.Value,
        enabled = field.Enabled,
        version_number = field.VersionNumber,
        created_at = Now,
    };

    private static object Profile(Guid productId, Version version) => new
    {
        id = version.Id,
        product_id = productId,
        version_number = version.Number,
        min_camera_score = version.MinimumScore,
        expected_camera_count = version.ExpectedCount,
        barcode_format = new { },
        created_at = Now,
    };

    private static HttpResponseMessage Ok(object body) => Json(200, body);

    private static HttpResponseMessage Json(int status, object body) =>
        BackendJson.Response((HttpStatusCode)status, JsonSerializer.Serialize(body));

    private static HttpResponseMessage NotFound() => BackendJson.Error(404, "not_found", "The record does not exist.");

    private static HttpResponseMessage Invalid(string field, string message) => BackendJson.Response(
        HttpStatusCode.UnprocessableEntity,
        JsonSerializer.Serialize(new
        {
            error_code = "validation_error",
            message = "Request validation failed.",
            correlation_id = "c",
            details = new[] { new { field, message } },
        }));

    private sealed record Row(Guid Id, Guid? Parent, string Code, string Name);

    private sealed record CustomFieldRow(
        Guid Id, Guid FactoryId, string Scope, Guid TargetId, string Name, string Value, bool Enabled, int VersionNumber);

    private sealed record Version(Guid Id, int Number, string MinimumScore, int ExpectedCount);
}
