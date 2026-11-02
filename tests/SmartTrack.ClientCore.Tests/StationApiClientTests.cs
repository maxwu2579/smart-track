using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Scanning;
using static SmartTrack.ClientCore.Tests.BackendJson;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// Same-machine production (revision 0009): the business requests go to the station API with the station
/// credential, which is read from a DPAPI file for the current Windows user and never shown.
/// </summary>
public sealed class StationApiClientTests : IDisposable
{
    private const string Credential = "stv2s_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopq";
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("SmartTrackV2.StationCredential.v1");
    private readonly string _folder = FakeStation.NewStateDirectory();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private string CredentialFile(string value, byte[]? entropy = null)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "station.credential");
        File.WriteAllBytes(path, Protect(Encoding.UTF8.GetBytes(value), entropy ?? Entropy));
        return path;
    }

    private static IOptions<ClientOptions> Options(string credentialFile) => Microsoft.Extensions.Options.Options.Create(new ClientOptions
    {
        Environment = "Production",
        ApiBaseUrl = FakeStation.BaseUrl,
        StationCredentialFile = credentialFile,
        HttpRetryCount = 2,
        HttpRetryDelayMilliseconds = 1,
    });

    private static (FakeScanApiClient Api, List<string?> Authorizations) Client(
        IOptions<ClientOptions> options, Func<SentRequest, int, HttpResponseMessage> respond)
    {
        var authorizations = new List<string?>();
        var recording = new RecordingHandler(respond);
        var capture = new CaptureHandler(authorizations) { InnerHandler = recording };
        var handler = new StationCredentialHandler(new StationCredential(options)) { InnerHandler = capture };
        var api = new FakeScanApiClient(
            new HttpClient(handler) { BaseAddress = new Uri(FakeStation.BaseUrl) }, options,
            new BackendLink(TimeProvider.System), NullLogger<FakeScanApiClient>.Instance)
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        return (api, authorizations);
    }

    private static ScanObservation Observation(bool synthetic) =>
        new(Guid.NewGuid(), Product, null, "SYN-ST-1", 90m, 12, new DateTimeOffset(2026, 10, 21, 1, 2, 3, TimeSpan.Zero))
        {
            Synthetic = synthetic,
        };

    [Fact]
    public async Task Station_mode_sends_to_the_station_api_with_the_credential_and_the_scan_source()
    {
        var sent = new List<SentRequest>();
        var (api, authorizations) = Client(Options(CredentialFile(Credential)), (request, _) =>
        {
            sent.Add(request);
            return Response(HttpStatusCode.Created, Scan(request, "PASS"));
        });

        Assert.True((await api.SubmitScanAsync(Observation(synthetic: true), CancellationToken.None)).IsConfirmed);
        Assert.True((await api.SubmitScanAsync(Observation(synthetic: false), CancellationToken.None)).IsConfirmed);

        Assert.All(sent, request => Assert.Equal("/api/v1/scan-events", request.Path));
        Assert.Equal("FAKE", sent[0].Json.GetProperty("scan_source").GetString());
        Assert.Equal("CAMERA", sent[1].Json.GetProperty("scan_source").GetString());
        Assert.All(authorizations, value => Assert.Equal($"Bearer {Credential}", value));
    }

    [Fact]
    public async Task A_refused_credential_is_a_refusal_and_is_never_retried()
    {
        var (api, _) = Client(Options(CredentialFile(Credential)), (_, _) => Response(
            HttpStatusCode.Unauthorized,
            """{"error_code":"station_authentication_required","message":"A valid station credential is required.","correlation_id":null}"""));

        var result = await api.StartDispatchAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(ApiOutcome.Refused, result.Outcome);
        Assert.Equal(1, result.Attempts);
        Assert.Equal("station_authentication_required", result.ErrorCode);
        Assert.DoesNotContain(Credential[6..], result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_or_unreadable_credential_stops_the_start_without_showing_it()
    {
        var missing = Assert.Throws<StationCredentialUnavailableException>(
            () => new StationCredential(Options(Path.Combine(_folder, "absent.credential"))));
        var otherPurpose = Assert.Throws<StationCredentialUnavailableException>(
            () => new StationCredential(Options(CredentialFile(Credential, Encoding.ASCII.GetBytes("another purpose")))));
        var malformed = Assert.Throws<StationCredentialUnavailableException>(
            () => new StationCredential(Options(CredentialFile("not-a-credential"))));

        foreach (var error in new[] { missing, otherPurpose, malformed })
        {
            Assert.DoesNotContain(Credential[6..], error.Message, StringComparison.Ordinal);
        }

        Assert.True(new StationCredential(Options(CredentialFile(Credential))).IsConfigured);
        Assert.False(new StationCredential(Options("")).IsConfigured);
    }

    private sealed class CaptureHandler(List<string?> authorizations) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            authorizations.Add(request.Headers.Authorization?.ToString());
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static byte[] Protect(byte[] data, byte[] entropy)
    {
        var input = new DataBlob();
        var salt = new DataBlob();
        var output = new DataBlob();
        var inputHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var saltHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            input.cbData = data.Length;
            input.pbData = inputHandle.AddrOfPinnedObject();
            salt.cbData = entropy.Length;
            salt.pbData = saltHandle.AddrOfPinnedObject();
            Assert.True(CryptProtectData(ref input, IntPtr.Zero, ref salt, IntPtr.Zero, IntPtr.Zero, 1, ref output));
            var bytes = new byte[output.cbData];
            Marshal.Copy(output.pbData, bytes, 0, output.cbData);
            LocalFree(output.pbData);
            return bytes;
        }
        finally
        {
            inputHandle.Free();
            saltHandle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags,
        ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
