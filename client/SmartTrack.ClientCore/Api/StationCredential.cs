using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Api;

/// <summary>The station credential cannot be used. The message is fixed text and never contains the credential.</summary>
public sealed class StationCredentialUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// The station credential of this client (same-machine production): read once, at start-up, from the file
/// named by <see cref="ClientOptions.StationCredentialFile"/>. The file is a Windows DPAPI blob for the current
/// user, written by the installation's management command; only this Windows account on this computer can read
/// it. The credential is kept in memory only, sent only as the Authorization header of business requests, and
/// never logged, shown or written anywhere.
/// </summary>
public sealed class StationCredential
{
    // Must match the backend's app.ops.dpapi.STATION_CREDENTIAL_ENTROPY.
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("SmartTrackV2.StationCredential.v1");

    private readonly string? _value;

    public StationCredential(IOptions<ClientOptions> options)
    {
        var path = options.Value.StationCredentialFile;
        if (path.Length == 0)
        {
            return;
        }

        byte[] blob;
        try
        {
            blob = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StationCredentialUnavailableException(
                "The station credential file is missing or cannot be read. Run the station setup (or re-key the station) for this Windows account.");
        }

        var value = Unprotect(blob);
        if (value is null || !IsWellFormed(value))
        {
            throw new StationCredentialUnavailableException(
                "The station credential cannot be read by this Windows account, or is damaged. Re-key the station for this Windows account.");
        }

        _value = value;
    }

    /// <summary>True when the client calls the station API with a credential.</summary>
    public bool IsConfigured => _value is not null;

    /// <summary>Adds the credential to a request. Nothing happens without a credential.</summary>
    internal void Apply(HttpRequestMessage request)
    {
        if (_value is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _value);
        }
    }

    /// <summary>The backend's format: a fixed prefix and 43 URL-safe base64 characters.</summary>
    internal static bool IsWellFormed(string value) =>
        value.Length == 49 && value.StartsWith("stv2s_", StringComparison.Ordinal)
        && value.Skip(6).All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string? Unprotect(byte[] blob)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var input = new DataBlob();
        var entropy = new DataBlob();
        var output = new DataBlob();
        var inputHandle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            input.cbData = blob.Length;
            input.pbData = inputHandle.AddrOfPinnedObject();
            entropy.cbData = Entropy.Length;
            entropy.pbData = entropyHandle.AddrOfPinnedObject();
            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output))
            {
                return null;
            }

            var bytes = new byte[output.cbData];
            Marshal.Copy(output.pbData, bytes, 0, output.cbData);
            try
            {
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                Array.Clear(bytes);
            }
        }
        finally
        {
            if (output.pbData != IntPtr.Zero)
            {
                LocalFree(output.pbData);
            }

            inputHandle.Free();
            entropyHandle.Free();
        }
    }

    private const int UiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags,
        ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}

/// <summary>Adds the station credential to every request of the business API clients (not to the health check).</summary>
public sealed class StationCredentialHandler(StationCredential credential) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        credential.Apply(request);
        return base.SendAsync(request, cancellationToken);
    }
}
