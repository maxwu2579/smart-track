using SmartTrack.ClientCore.Plc;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// PLC product-passage events and the confirmed NO_READ rule, with simulated events
/// only. Pairing and "cycle definitively complete" are given by the test (they are
/// not confirmed for the factory): no timeout and no FIFO order is assumed.
/// </summary>
public class PlcProductEventTests
{
    private static (SimulatedPlcProductEventSource Source, ProductPassageLedger Ledger) Rig() =>
        (new SimulatedPlcProductEventSource(TimeProvider.System), new ProductPassageLedger());

    [Fact]
    public async Task Simulated_product_events_are_delivered_in_order_each_with_its_own_id()
    {
        var (source, _) = Rig();
        var emitted = Enumerable.Range(0, 5).Select(_ => source.Emit()).ToList();
        source.Complete();

        var received = new List<PlcProductEvent>();
        await foreach (var item in source.Events.ReadAllAsync())
        {
            received.Add(item);
        }

        Assert.Equal(emitted, received);
        Assert.Equal(5, received.Select(e => e.LocalId).Distinct().Count());
        Assert.Throws<InvalidOperationException>(() => source.Emit());
    }

    [Fact]
    public void A_product_with_its_camera_result_is_not_a_no_read()
    {
        var (source, ledger) = Rig();
        var product = source.Emit();
        Assert.True(ledger.Register(product));

        Assert.Equal(CameraAttachResult.Attached, ledger.AttachCameraResult(product.LocalId, Guid.NewGuid()));
        Assert.Equal(ProductCycleResult.CameraResultAttached, ledger.CompleteCycle(product.LocalId));
    }

    [Fact]
    public void A_product_without_a_camera_result_when_its_cycle_is_complete_is_no_read_exactly_once()
    {
        var (source, ledger) = Rig();
        var product = source.Emit();
        ledger.Register(product);

        Assert.Equal(ProductCycleResult.NoReadRequired, ledger.CompleteCycle(product.LocalId));
        Assert.Equal(ProductCycleResult.AlreadyCompleted, ledger.CompleteCycle(product.LocalId));
        Assert.Equal(0, ledger.OpenCycles);
    }

    [Fact]
    public void While_the_camera_is_disconnected_every_product_event_becomes_one_no_read()
    {
        var (source, ledger) = Rig();
        // No Camera result arrives for any product (Camera disconnected).
        var products = Enumerable.Range(0, 3).Select(_ => source.Emit()).ToList();
        products.ForEach(p => ledger.Register(p));

        var outcomes = products.Select(p => ledger.CompleteCycle(p.LocalId)).ToList();

        Assert.All(outcomes, o => Assert.Equal(ProductCycleResult.NoReadRequired, o));
    }

    [Fact]
    public void Without_product_events_nothing_is_ever_a_no_read()
    {
        // A Camera disconnection alone is a communication fault, handled elsewhere: no product, no record.
        var (_, ledger) = Rig();

        Assert.Equal(0, ledger.OpenCycles);
        Assert.Equal(ProductCycleResult.UnknownProduct, ledger.CompleteCycle(Guid.NewGuid()));
        Assert.Equal(CameraAttachResult.UnknownProduct, ledger.AttachCameraResult(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public void Cycles_may_complete_in_any_order_no_fifo_is_assumed()
    {
        var (source, ledger) = Rig();
        var (a, b, c) = (source.Emit(), source.Emit(), source.Emit());
        foreach (var p in new[] { a, b, c })
        {
            ledger.Register(p);
        }

        ledger.AttachCameraResult(b.LocalId, Guid.NewGuid());

        Assert.Equal(ProductCycleResult.CameraResultAttached, ledger.CompleteCycle(b.LocalId));
        Assert.Equal(ProductCycleResult.NoReadRequired, ledger.CompleteCycle(c.LocalId));
        Assert.Equal(1, ledger.OpenCycles);
        Assert.Equal(ProductCycleResult.NoReadRequired, ledger.CompleteCycle(a.LocalId));
    }

    [Fact]
    public void A_late_or_second_camera_result_is_not_attached_and_does_not_undo_the_no_read()
    {
        var (source, ledger) = Rig();
        var late = source.Emit();
        var twice = source.Emit();
        ledger.Register(late);
        ledger.Register(twice);

        Assert.Equal(ProductCycleResult.NoReadRequired, ledger.CompleteCycle(late.LocalId));
        Assert.Equal(CameraAttachResult.CycleAlreadyCompleted, ledger.AttachCameraResult(late.LocalId, Guid.NewGuid()));
        Assert.Equal(ProductCycleResult.AlreadyCompleted, ledger.CompleteCycle(late.LocalId));

        Assert.Equal(CameraAttachResult.Attached, ledger.AttachCameraResult(twice.LocalId, Guid.NewGuid()));
        Assert.Equal(CameraAttachResult.AlreadyHasCameraResult, ledger.AttachCameraResult(twice.LocalId, Guid.NewGuid()));
        Assert.False(ledger.Register(twice));
    }
}
