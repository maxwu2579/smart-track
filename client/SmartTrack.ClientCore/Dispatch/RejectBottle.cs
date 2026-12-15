using System.Globalization;

namespace SmartTrack.ClientCore.Dispatch;

/// <summary>
/// Which bottle a Reject is for, in trigger mode: the bottle counter's value when the bottle stopped under the camera,
/// and the D register the PLC reads it from. The real driver writes <see cref="Number"/> to <see cref="Device"/> just
/// before the Reject signal, so the PLC can reject that bottle even when the next one has already stopped
/// (owner decision 2026-12-15). Null outside trigger mode, or when no number register is set.
/// </summary>
/// <param name="Device">A D register, for example D201 (validated by <see cref="Production.BottleTriggerSettings"/>).</param>
/// <param name="Number">The counter word exactly as read from the PLC (16 bits, written back unchanged).</param>
public sealed record RejectBottle(string Device, short Number)
{
    /// <summary>The number as the PLC engineer sees it (0-65535).</summary>
    public string Shown => ((ushort)Number).ToString(CultureInfo.InvariantCulture);
}
