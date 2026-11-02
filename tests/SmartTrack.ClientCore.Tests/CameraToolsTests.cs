using System.Net;
using System.Net.Sockets;
using System.Text;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

public sealed class CameraToolsTests
{
    private static CameraLineResult ParsedOk() => CameraLineParser.Parse("OCR=ABC;Score=90;Count=12"u8);

    private static CameraConnectionSettings Endpoint(int port)
    {
        var problems = CameraConnectionSettings.Validate(
            CameraOptions.SickTcpMode,
            IPAddress.Loopback.ToString(),
            port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            out var settings);

        Assert.Empty(problems);
        return Assert.IsType<CameraConnectionSettings>(settings);
    }

    [Fact]
    public void Camera_line_log_keeps_only_the_newest_two_hundred_entries()
    {
        var log = new CameraLineLog();
        var at = DateTimeOffset.UtcNow;

        for (var index = 0; index < CameraLineLog.Capacity + 1; index++)
        {
            var bytes = Encoding.UTF8.GetBytes(index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
            log.Add(at, bytes, ParsedOk());
        }

        var entries = log.Snapshot();

        Assert.Equal(CameraLineLog.Capacity, entries.Count);
        Assert.Equal("001", Encoding.UTF8.GetString(entries[0].RawBytes.Span));
        Assert.Equal("200", Encoding.UTF8.GetString(entries[^1].RawBytes.Span));
    }

    [Fact]
    public void Camera_line_log_caps_each_entry_at_five_hundred_twelve_bytes()
    {
        var log = new CameraLineLog();
        var bytes = Enumerable.Repeat((byte)'A', CameraLineLog.MaxContentBytes + 20).ToArray();

        log.Add(DateTimeOffset.UtcNow, bytes, ParsedOk());

        var entry = Assert.Single(log.Snapshot());
        Assert.Equal(CameraLineLog.MaxContentBytes, entry.RawBytes.Length);
        Assert.True(entry.Truncated);
        Assert.EndsWith("… [truncated]", CameraLineLog.DisplayContent(entry), StringComparison.Ordinal);
    }

    [Fact]
    public void Camera_line_log_clear_removes_current_session_entries()
    {
        var log = new CameraLineLog();
        log.Add(DateTimeOffset.UtcNow, "OCR=ABC;Score=90;Count=12"u8, ParsedOk());

        log.Clear();

        Assert.Empty(log.Snapshot());
    }

    [Fact]
    public void Camera_line_log_version_changes_after_add_and_clear()
    {
        var log = new CameraLineLog();
        var initialVersion = log.Version;

        log.Add(DateTimeOffset.UtcNow, "OCR=ABC;Score=90;Count=12"u8, ParsedOk());
        var versionAfterAdd = log.Version;

        log.Clear();

        Assert.True(versionAfterAdd > initialVersion);
        Assert.True(log.Version > versionAfterAdd);
    }

    [Fact]
    public void Camera_line_display_escapes_line_breaks_and_control_bytes()
    {
        var log = new CameraLineLog();
        byte[] bytes = [(byte)'A', (byte) '\r', (byte) '\n', (byte) '\t', 0x01];
        log.Add(DateTimeOffset.UtcNow, bytes, ParsedOk());

        var entry = Assert.Single(log.Snapshot());

        Assert.Equal("A\\r\\n\\x09\\x01", CameraLineLog.DisplayContent(entry));
    }

    [Fact]
    public async Task Camera_connection_test_reports_open_loopback_tcp_port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var result = await new CameraConnectionTester().TestAsync(Endpoint(port), true, 2);

        Assert.True(result.TcpPortOpen);
        Assert.Equal("TCP port open", result.TcpText);
    }

    [Fact]
    public async Task Camera_connection_test_reports_closed_loopback_tcp_port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var result = await new CameraConnectionTester().TestAsync(Endpoint(port), true, 2);

        Assert.False(result.TcpPortOpen);
        Assert.Equal("TCP port closed or filtered", result.TcpText);
    }

    [Fact]
    public async Task Camera_connection_test_without_start_approval_does_not_attempt_tcp()
    {
        var tcpCalls = 0;
        var tester = new CameraConnectionTester(
            (_, _, _) => Task.FromResult<long?>(null),
            (_, _, _, _) =>
            {
                tcpCalls++;
                return Task.FromResult(true);
            });

        var result = await tester.TestAsync(Endpoint(12345), false, 2);

        Assert.Null(result.TcpPortOpen);
        Assert.Equal("TCP test needs the camera start approval", result.TcpText);
        Assert.Equal(0, tcpCalls);
    }
}
