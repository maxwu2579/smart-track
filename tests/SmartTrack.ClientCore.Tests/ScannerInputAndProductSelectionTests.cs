using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Tests;

public sealed class ScannerInputAndProductSelectionTests
{
    [Fact]
    public void Fast_characters_complete_on_enter_as_one_value()
    {
        var reader = new ScannerInputReader(timestampFrequency: 1000);

        Append(reader, "PROD-123", startTimestamp: 0, intervalMilliseconds: 10);

        Assert.Equal("PROD-123", reader.Complete(timestamp: 81));
        Assert.False(reader.HasBufferedInput);
    }

    [Fact]
    public void Character_gap_over_limit_discards_the_previous_partial_value()
    {
        var reader = new ScannerInputReader(timestampFrequency: 1000);

        Append(reader, "ABCD", startTimestamp: 0, intervalMilliseconds: 60);

        Assert.Null(reader.Complete(timestamp: 241));
    }

    [Fact]
    public void Tab_completes_and_inactivity_completes_only_at_the_timeout()
    {
        var reader = new ScannerInputReader(timestampFrequency: 1000);
        Append(reader, "ITEM-42", startTimestamp: 0, intervalMilliseconds: 10);

        Assert.Equal("ITEM-42", reader.Complete(timestamp: 71));

        Append(reader, "ITEM-43", startTimestamp: 1000, intervalMilliseconds: 10);
        Assert.Null(reader.CompleteAfterInactivity(timestamp: 1179));
        Assert.Equal("ITEM-43", reader.CompleteAfterInactivity(timestamp: 1180));

        Append(reader, "ITEM-44", startTimestamp: 2000, intervalMilliseconds: 10);
        Assert.Equal("ITEM-44", reader.Complete(timestamp: 2061));
    }

    [Fact]
    public void Values_require_printable_characters_and_four_to_sixty_four_characters()
    {
        var reader = new ScannerInputReader(timestampFrequency: 1000);

        Append(reader, "ABC", startTimestamp: 0, intervalMilliseconds: 1);
        Assert.Null(reader.Complete(timestamp: 3));

        Append(reader, "AB\nCD", startTimestamp: 100, intervalMilliseconds: 1);
        Assert.Null(reader.Complete(timestamp: 105));

        Append(reader, new string('A', ScannerInputReader.MaximumLength), startTimestamp: 200, intervalMilliseconds: 1);
        Assert.Equal(new string('A', ScannerInputReader.MaximumLength), reader.Complete(timestamp: 264));

        Append(reader, new string('B', ScannerInputReader.MaximumLength + 1), startTimestamp: 300, intervalMilliseconds: 1);
        Assert.Null(reader.Complete(timestamp: 366));
    }

    [Fact]
    public void Exact_duplicate_is_suppressed_and_refreshes_the_two_second_window()
    {
        var reader = new ScannerInputReader(timestampFrequency: 1000);

        Append(reader, "PART-1", startTimestamp: 0, intervalMilliseconds: 1);
        Assert.Equal("PART-1", reader.Complete(timestamp: 6));

        Append(reader, "PART-1", startTimestamp: 100, intervalMilliseconds: 1);
        Assert.Null(reader.Complete(timestamp: 106));

        Append(reader, "PART-1", startTimestamp: 2000, intervalMilliseconds: 1);
        Assert.Null(reader.Complete(timestamp: 2006));

        Append(reader, "PART-1", startTimestamp: 4006, intervalMilliseconds: 1);
        Assert.Equal("PART-1", reader.Complete(timestamp: 4012));
    }

    [Fact]
    public void Product_matching_is_exact_and_case_sensitive()
    {
        var product = Product("P-100");
        var decision = ScannerProductSelector.Decide("P-100", [product], null, false, false, false);

        Assert.Equal(ScannerProductSelectionKind.Select, decision.Kind);
        Assert.Same(product, decision.Product);
        Assert.Equal(
            ScannerProductSelectionKind.UnknownProduct,
            ScannerProductSelector.Decide("p-100", [product], null, false, false, false).Kind);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Already_selected_product_is_a_no_op(bool isRunning, bool isStarting, bool isBatchLocked)
    {
        var product = Product("P-100");

        var decision = ScannerProductSelector.Decide("P-100", [product], product, isRunning, isStarting, isBatchLocked);

        Assert.Equal(ScannerProductSelectionKind.AlreadySelected, decision.Kind);
        Assert.Same(product, decision.Product);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Product_change_is_refused_while_running_or_starting(
        bool isRunning,
        bool isStarting,
        bool isBatchLocked)
    {
        var current = Product("P-OLD");
        var next = Product("P-NEW");

        var decision = ScannerProductSelector.Decide(
            "P-NEW",
            [current, next],
            current,
            isRunning,
            isStarting,
            isBatchLocked);

        Assert.Equal(ScannerProductSelectionKind.Running, decision.Kind);
        Assert.Same(next, decision.Product);
    }

    [Fact]
    public void Product_change_requires_confirmation_when_unlocked()
    {
        var current = Product("P-OLD");
        var next = Product("P-NEW");

        var decision = ScannerProductSelector.Decide("P-NEW", [current, next], current, false, false, false);

        Assert.Equal(ScannerProductSelectionKind.ConfirmSwitch, decision.Kind);
        Assert.Same(next, decision.Product);
    }

    [Fact]
    public void Stopped_locked_batch_requires_confirmation_to_unlock_and_switch()
    {
        var current = Product("P-OLD");
        var next = Product("P-NEW");

        var decision = ScannerProductSelector.Decide("P-NEW", [current, next], current, false, false, true);

        Assert.Equal(ScannerProductSelectionKind.ConfirmUnlockAndSwitch, decision.Kind);
        Assert.Same(next, decision.Product);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void First_product_is_selected_without_confirmation(bool isBatchLocked)
    {
        var product = Product("P-100");

        var decision = ScannerProductSelector.Decide("P-100", [product], null, false, false, isBatchLocked);

        Assert.Equal(ScannerProductSelectionKind.Select, decision.Kind);
        Assert.Same(product, decision.Product);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Unknown_product_does_not_change_the_selection(bool isRunning, bool isStarting, bool isBatchLocked)
    {
        var current = Product("P-OLD");

        var decision = ScannerProductSelector.Decide("UNKNOWN", [current], current, isRunning, isStarting, isBatchLocked);

        Assert.Equal(ScannerProductSelectionKind.UnknownProduct, decision.Kind);
        Assert.Null(decision.Product);
    }

    private static ProductResponse Product(string code)
    {
        return new ProductResponse
        {
            Id = Guid.NewGuid(),
            FactoryId = Guid.NewGuid(),
            Code = code,
            Name = code,
        };
    }

    private static void Append(ScannerInputReader reader, string value, long startTimestamp, int intervalMilliseconds)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var timestamp = startTimestamp + (index * intervalMilliseconds);
            reader.Append(value[index], timestamp);
        }
    }
}
