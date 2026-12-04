using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.History;

namespace SmartTrack.ClientCore.Tests;

public sealed class ExportTemplateTests
{
    private static ExportTemplateDraft Draft()
    {
        var draft = new ExportTemplateDraft { Name = "SIRIM" };
        draft.Columns.Add(new("barcode", "Serial"));
        draft.Columns.Add(new("barcode", "OCR"));
        return draft;
    }

    [Fact]
    public void Defaults_order_repeated_sources_and_normalized_duplicate_headers()
    {
        var draft = Draft();
        Assert.Equal(480, draft.UtcOffsetMinutes);
        Assert.Equal("xlsx", draft.FileFormat);
        Assert.Null(draft.Problem());
        draft.Move(1, -1);
        Assert.Equal("OCR", draft.Columns[0].Header);
        draft.Move(0, -1);
        Assert.Equal("OCR", draft.Columns[0].Header);
        draft.Columns[0] = new("barcode", "e\u0301");
        draft.Columns[1] = new("barcode", "é");
        Assert.Contains("repeated", draft.Problem());
    }

    [Fact]
    public void Column_count_header_length_and_offset_boundaries()
    {
        var draft = Draft();
        draft.Columns.Clear();
        Assert.NotNull(draft.Problem());
        draft.Columns.Add(new("fixed:品牌", "品牌 / model (text)"));
        foreach (var offset in new[] { -720, 0, 840 })
        {
            draft.UtcOffsetMinutes = offset;
            Assert.Null(draft.Problem());
        }
        draft.Columns[0] = new("barcode", new string('x', 129));
        Assert.NotNull(draft.Problem());
        draft.Columns.Clear();
        draft.Columns.AddRange(Enumerable.Range(0, 65).Select(n => new ExportColumn("barcode", "H" + n)));
        Assert.NotNull(draft.Problem());
    }

    [Fact]
    public async Task Template_api_serializes_columns_version_and_confirms_bodyless_delete()
    {
        var factory = Guid.NewGuid();
        var template = Guid.NewGuid();
        var handler = new RecordingHandler((request, _) =>
        {
            Assert.Contains("export-templates/" + template, request.Path);
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Contains("expected_version=2", request.PathAndQuery);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            Assert.Equal(1, request.Json.GetProperty("expected_version").GetInt32());
            Assert.Equal("barcode", request.Json.GetProperty("columns")[0].GetProperty("source").GetString());
            Assert.Equal(480, request.Json.GetProperty("utc_offset_minutes").GetInt32());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"{{template}}","factory_id":"{{factory}}","name":"SIRIM","utc_offset_minutes":480,"file_format":"xlsx","columns":[{"source":"barcode","header":"OCR"}],"version_number":2}""", Encoding.UTF8, "application/json"),
            };
        });
        var station = FakeStation.Over(handler);
        try
        {
            var saved = await station.Api.SaveExportTemplateAsync(factory, template, 1, Draft(), CancellationToken.None);
            Assert.True(saved.IsConfirmed);
            Assert.Equal(2, saved.Value!.VersionNumber);
            Assert.True((await station.Api.DeleteExportTemplateAsync(template, 2, CancellationToken.None)).IsConfirmed);
            Assert.Equal(2, handler.Requests.Count);
        }
        finally
        {
            station.Exit();
        }
    }

    [Theory]
    [InlineData("STANDARD", 480, "xlsx")]
    [InlineData(" Name", 480, "xlsx")]
    [InlineData("Name\n", 480, "xlsx")]
    [InlineData("Name", -735, "xlsx")]
    [InlineData("Name", 855, "xlsx")]
    [InlineData("Name", 481, "xlsx")]
    [InlineData("Name", 480, "exe")]
    public void Invalid_drafts_are_rejected(string name, int offset, string format)
    {
        var draft = Draft();
        draft.Name = name;
        draft.UtcOffsetMinutes = offset;
        draft.FileFormat = format;
        Assert.NotNull(draft.Problem());
    }

    [Theory]
    [InlineData("fixed:品牌", true)]
    [InlineData("camera:serial", true)]
    [InlineData("camera:Serial", false)]
    [InlineData("camera:品牌", false)]
    [InlineData("fixed:品牌！", true)]
    [InlineData("fixed: 品牌", false)]
    [InlineData("unknown", false)]
    public void Sources_use_their_own_name_rules(string source, bool valid)
    {
        Assert.Equal(valid, ExportTemplateDraft.ValidSource(source));
        Assert.False(ExportTemplateDraft.ValidSource("fixed:\ud800"));
    }

    [Fact]
    public void Selection_is_factory_specific_and_bad_files_fall_back_to_standard()
    {
        var folder = Path.Combine(Path.GetTempPath(), "stv2-template-pref-" + Guid.NewGuid());
        var factory = Guid.NewGuid();
        var other = Guid.NewGuid();
        var template = Guid.NewGuid();
        try
        {
            ExportTemplateSelection.Save(factory, template, folder);
            Assert.Equal(template, ExportTemplateSelection.Read(factory, folder));
            Assert.Null(ExportTemplateSelection.Read(other, folder));
            File.WriteAllText(Path.Combine(folder, $"export-template-{factory}.json"), "bad");
            Assert.Null(ExportTemplateSelection.Read(factory, folder));
            ExportTemplateSelection.Save(factory, null, folder);
            Assert.Null(ExportTemplateSelection.Read(factory, folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Blank_notice_is_advisory_and_decodes_unicode_and_more()
    {
        var encoded = Uri.EscapeDataString("""{"columns":[{"header":"品牌","blank":1200}],"more":3}""");
        var notice = ExportBlankNotice.Parse(encoded);
        Assert.Contains("品牌", notice);
        Assert.Contains("and 3 more column(s)", notice);
        Assert.Null(ExportBlankNotice.Parse("broken"));
        Assert.Null(ExportBlankNotice.Parse("%7B%7D"));
        Assert.Null(ExportBlankNotice.Parse(null));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    [Theory]
    [InlineData("text/csv", true, true)]
    [InlineData("text/csv", false, false)]
    [InlineData("text/html", true, false)]
    public async Task Csv_checks_route_media_bom_and_preserves_destination_on_failure(string media, bool bom, bool saved)
    {
        var template = Guid.NewGuid();
        var payload = Encoding.UTF8.GetBytes("\"品牌\"\r\n\"00114503\"\r\n");
        byte[] bytes = bom ? [0xef, 0xbb, 0xbf, .. payload] : payload;
        var handler = new Handler(request =>
        {
            Assert.Contains("export.csv", request.RequestUri!.AbsolutePath);
            Assert.Contains("template_id=" + template, request.RequestUri.Query);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(media);
            response.Content.Headers.ContentLength = bytes.Length;
            response.Headers.Add("X-SmartTrack-Export-Blanks", "invalid advisory JSON");
            return response;
        });
        var client = Create(handler);
        var folder = Path.Combine(Path.GetTempPath(), "stv2-template-csv-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "out.csv");
        File.WriteAllText(path, "original");
        try
        {
            var result = await client.ExportAsync(new HistoryQuery(), path, CancellationToken.None, template, "csv");
            Assert.Equal(saved, result.Saved);
            Assert.Equal(1, handler.Calls);
            Assert.Null(result.BlankWarning);
            Assert.Equal(saved ? bytes : Encoding.UTF8.GetBytes("original"), File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(folder, "*.partial"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(404, "station_scope_not_found", "no longer exists")]
    [InlineData(404, "export_template_not_found", "no longer exists")]
    [InlineData(422, "export_template_format_mismatch", "format")]
    public async Task Deleted_or_changed_templates_never_save_or_retry(int status, string code, string message)
    {
        var handler = new Handler(_ => new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent($$"""{"error_code":"{{code}}","message":"refused"}""", Encoding.UTF8, "application/json"),
        });
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".xlsx");
        var result = await Create(handler).ExportAsync(new HistoryQuery(), path, CancellationToken.None, Guid.NewGuid());
        Assert.False(result.Saved);
        Assert.Contains(message, result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(path));
        Assert.Equal(1, handler.Calls);
    }

    private static HistoryExportClient Create(Handler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri(FakeStation.BaseUrl) },
        Options.Create(new ClientOptions { Environment = "Test", ApiBaseUrl = FakeStation.BaseUrl, FakeScanEnabled = true }),
        new BackendLink(TimeProvider.System), NullLogger<HistoryExportClient>.Instance);
}
