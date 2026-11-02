using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SmartTrack.ClientCore.Configuration;

namespace SmartTrack.ClientCore.Scanning;

/// <summary>ICMP and TCP connection probes for the Camera settings page. Sends no application data.</summary>
public sealed class CameraConnectionTester
{
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(2);
    private readonly Func<IPAddress, TimeSpan, CancellationToken, Task<long?>> _ping;
    private readonly Func<IPAddress, int, TimeSpan, CancellationToken, Task<bool>> _tcp;

    public CameraConnectionTester()
        : this(PingAsync, ConnectTcpAsync)
    {
    }

    internal CameraConnectionTester(
        Func<IPAddress, TimeSpan, CancellationToken, Task<long?>> ping,
        Func<IPAddress, int, TimeSpan, CancellationToken, Task<bool>> tcp)
    {
        _ping = ping;
        _tcp = tcp;
    }

    /// <summary>Runs a bounded ping, then optionally opens and immediately disposes a TCP connection.</summary>
    public async Task<CameraConnectionTestResult> TestAsync(
        CameraConnectionSettings settings, bool realCameraConnectionApproved, int connectTimeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.SelectsRealCamera || !IPAddress.TryParse(settings.Host, out var address)
            || settings.Port is not (>= 1 and <= 65535) || connectTimeoutSeconds is < 1 or > 60)
        {
            throw new ArgumentException("A valid SICK TCP endpoint and connect timeout are required.", nameof(settings));
        }

        var pingTime = await _ping(address, PingTimeout, cancellationToken).ConfigureAwait(false);
        bool? tcpOpen = null;
        if (realCameraConnectionApproved)
        {
            tcpOpen = await _tcp(address, settings.Port.Value, TimeSpan.FromSeconds(connectTimeoutSeconds), cancellationToken)
                .ConfigureAwait(false);
        }

        return new CameraConnectionTestResult(pingTime, tcpOpen);
    }

    private static async Task<long?> PingAsync(IPAddress address, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var ping = new Ping();
        try
        {
            var timeoutMilliseconds = checked((int)timeout.TotalMilliseconds);
            var reply = await ping.SendPingAsync(address, timeoutMilliseconds)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> ConnectTcpAsync(
        IPAddress address, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var client = new TcpClient(address.AddressFamily);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await client.ConnectAsync(address, port, timeoutSource.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>The measured probe outcomes. A null TCP result means startup approval was not given.</summary>
public sealed record CameraConnectionTestResult(long? PingRoundtripMilliseconds, bool? TcpPortOpen)
{
    public string PingText => PingRoundtripMilliseconds is { } milliseconds
        ? $"Ping reply ({milliseconds} ms)"
        : "No ping reply";

    public string TcpText => TcpPortOpen switch
    {
        true => "TCP port open",
        false => "TCP port closed or filtered",
        null => "TCP test needs the camera start approval",
    };
}
