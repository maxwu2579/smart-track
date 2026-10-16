using System.Threading.Channels;

namespace SmartTrack.ClientCore.Plc;

/// <summary>
/// One product-passage report received from the PLC (Phase 2, preparation only).
/// Deliberately minimal: what a real PLC event carries (device, edge, counter,
/// sequence or product number) is not confirmed, so it holds only a local ID given
/// when it was received and the Windows time of receipt. It is not a scan, says
/// nothing about the Camera, and does not mean the scan cycle is complete.
/// </summary>
public sealed record PlcProductEvent(Guid LocalId, DateTimeOffset ReceivedAt);

/// <summary>
/// Where product-passage events come from. How the real PLC reports a product
/// (pushed or polled, which device, which edge) is not confirmed, and no real
/// source exists. Events are delivered in the order received.
/// </summary>
public interface IPlcProductEventSource
{
    ChannelReader<PlcProductEvent> Events { get; }
}

/// <summary>A local stand-in that emits product events on demand (tests and simulations only).</summary>
public sealed class SimulatedPlcProductEventSource(TimeProvider time) : IPlcProductEventSource
{
    private readonly Channel<PlcProductEvent> _events = Channel.CreateUnbounded<PlcProductEvent>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

    public ChannelReader<PlcProductEvent> Events => _events.Reader;

    public PlcProductEvent Emit()
    {
        var item = new PlcProductEvent(Guid.NewGuid(), time.GetUtcNow());
        if (!_events.Writer.TryWrite(item))
        {
            throw new InvalidOperationException("The simulated PLC event source is closed.");
        }

        return item;
    }

    public void Complete() => _events.Writer.TryComplete();
}

/// <summary>What became of one product event when its scan cycle was declared complete.</summary>
public enum ProductCycleResult
{
    /// <summary>A Camera result was attached: that scan is the record of this product. Nothing more to record.</summary>
    CameraResultAttached,

    /// <summary>No Camera result was attached: record NO_READ for this product, once. NO_READ never issues a Reject.</summary>
    NoReadRequired,

    /// <summary>This product's cycle was already completed: nothing is recorded again.</summary>
    AlreadyCompleted,

    UnknownProduct,
}

public enum CameraAttachResult
{
    Attached,

    /// <summary>The product already has a Camera result; the second one is not attached (needs a decision).</summary>
    AlreadyHasCameraResult,

    /// <summary>The product's cycle was already completed (a late result; needs a decision).</summary>
    CycleAlreadyCompleted,

    UnknownProduct,
}

/// <summary>
/// The confirmed factory NO_READ rule, for each product event: a PLC product event
/// with no corresponding Camera result when its scan cycle is definitively complete
/// is NO_READ, recorded once, and never a Reject. This holds also while the Camera
/// is disconnected; a Camera disconnection without a product event is a
/// communication fault and is not handled here.
///
/// It decides neither of the two things that are not confirmed:
/// - which Camera result belongs to which product event (the caller attaches it), and
/// - when a scan cycle is definitively complete (the caller says so).
/// No timeout, no FIFO pairing and no cycle number are assumed. Not wired into
/// the Console: production matching is NOT implemented.
/// </summary>
public sealed class ProductPassageLedger
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];

    private sealed class Entry
    {
        public Guid? CameraScan { get; set; }

        public bool Completed { get; set; }
    }

    /// <summary>False when the event was already registered (nothing changes).</summary>
    public bool Register(PlcProductEvent productEvent)
    {
        ArgumentNullException.ThrowIfNull(productEvent);
        lock (_gate)
        {
            return _entries.TryAdd(productEvent.LocalId, new Entry());
        }
    }

    public CameraAttachResult AttachCameraResult(Guid productEventId, Guid scanEventId)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(productEventId, out var entry))
            {
                return CameraAttachResult.UnknownProduct;
            }

            if (entry.Completed)
            {
                return CameraAttachResult.CycleAlreadyCompleted;
            }

            if (entry.CameraScan is not null)
            {
                return CameraAttachResult.AlreadyHasCameraResult;
            }

            entry.CameraScan = scanEventId;
            return CameraAttachResult.Attached;
        }
    }

    /// <summary>The caller has established that this product's scan cycle is definitively complete.</summary>
    public ProductCycleResult CompleteCycle(Guid productEventId)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(productEventId, out var entry))
            {
                return ProductCycleResult.UnknownProduct;
            }

            if (entry.Completed)
            {
                return ProductCycleResult.AlreadyCompleted;
            }

            entry.Completed = true;
            return entry.CameraScan is null ? ProductCycleResult.NoReadRequired : ProductCycleResult.CameraResultAttached;
        }
    }

    public int OpenCycles
    {
        get { lock (_gate) { return _entries.Values.Count(entry => !entry.Completed); } }
    }
}
