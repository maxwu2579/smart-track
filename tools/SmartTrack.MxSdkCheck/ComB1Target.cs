using System.Globalization;
using System.Runtime.Versioning;
using SmartTrack.ClientCore.Dispatch;

namespace SmartTrack.MxSdkCheck;

/// <summary>
/// The ActUtlType object as B1 may use it, and nothing more: created on its own STA thread, its logical
/// station set and read back, and released on that same thread. There is deliberately no member that calls a
/// method of the object (no Open, SetDevice, GetDevice or Close, and no generic call): the B1 boundary is the
/// shape of this type. Reuses the client's <see cref="StaComWorker"/> and <see cref="StaComObject"/>.
/// </summary>
internal interface IB1Target
{
    /// <summary>The STA thread's managed id and apartment, read on that thread.</summary>
    (int ThreadId, string Apartment) Owner();

    /// <summary>Sets <c>ActLogicalStationNumber</c>; returns the thread it ran on.</summary>
    int SetLogicalStationNumber(int value);

    /// <summary>Reads <c>ActLogicalStationNumber</c>; with the thread it ran on.</summary>
    (int Value, int ThreadId) GetLogicalStationNumber();

    /// <summary>Releases the object on its STA thread (calls nothing on it); returns that thread. Idempotent.</summary>
    int Release();

    /// <summary>Ends the STA thread once its queued work has run.</summary>
    void End();
}

[SupportedOSPlatform("windows")]
internal sealed class ComB1Target : IB1Target
{
    private readonly StaComWorker _sta;
    private readonly StaComObject _object;

    private ComB1Target(StaComWorker sta, StaComObject instance)
    {
        _sta = sta;
        _object = instance;
    }

    /// <summary>Creates the object on a new dedicated STA thread. Nothing is set or called on it.</summary>
    public static ComB1Target Create(string progId)
    {
        var sta = new StaComWorker("MX B1 check STA");
        try
        {
            return new ComB1Target(sta, StaComObject.Create(sta, progId));
        }
        catch
        {
            sta.Dispose();
            throw;
        }
    }

    public (int ThreadId, string Apartment) Owner() =>
        _sta.Invoke(() => (Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState().ToString()));

    public int SetLogicalStationNumber(int value) => _sta.Invoke(() =>
    {
        _object.Set(B1Check.LogicalStationProperty, value);
        return Environment.CurrentManagedThreadId;
    });

    public (int Value, int ThreadId) GetLogicalStationNumber() => _sta.Invoke(() =>
    {
        var value = Convert.ToInt32(_object.Get(B1Check.LogicalStationProperty), CultureInfo.InvariantCulture);
        return (value, Environment.CurrentManagedThreadId);
    });

    public int Release() => _sta.Invoke(() =>
    {
        _object.Dispose();
        return Environment.CurrentManagedThreadId;
    });

    public void End() => _sta.Dispose();
}
