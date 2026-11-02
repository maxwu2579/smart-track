using System.Globalization;
using System.Text;

namespace SmartTrack.ClientCore.Scanning;

/// <summary>Builds a keyboard-wedge scanner value without depending on device I/O.</summary>
public sealed class ScannerInputReader
{
    public const int InterCharacterLimitMilliseconds = 50;
    public const int InactivityTimeoutMilliseconds = 120;
    public const int MinimumLength = 4;
    public const int MaximumLength = 64;
    public const int DuplicateWindowMilliseconds = 2000;

    private readonly long _timestampFrequency;
    private readonly StringBuilder _buffer = new();
    private long? _lastCharacterTimestamp;
    private bool _invalid;
    private string? _lastCompletedValue;
    private long _lastCompletedTimestamp;

    public ScannerInputReader(long timestampFrequency)
    {
        if (timestampFrequency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        }

        _timestampFrequency = timestampFrequency;
    }

    public bool HasBufferedInput => _lastCharacterTimestamp is not null;

    /// <summary>Appends one printable character and returns a prior value if its inactivity timeout elapsed.</summary>
    public string? Append(char character, long timestamp)
    {
        string? completed = null;
        if (_lastCharacterTimestamp is { } previousTimestamp)
        {
            if (timestamp < previousTimestamp)
            {
                ClearCurrent();
            }
            else
            {
                var elapsed = ElapsedMilliseconds(previousTimestamp, timestamp);
                if (elapsed >= InactivityTimeoutMilliseconds)
                {
                    var completionTimestamp = AddMilliseconds(previousTimestamp, InactivityTimeoutMilliseconds);
                    completed = CompleteCurrent(completionTimestamp);
                }
                else if (elapsed > InterCharacterLimitMilliseconds)
                {
                    ClearCurrent();
                }
            }
        }

        if (_lastCharacterTimestamp is null)
        {
            _lastCharacterTimestamp = timestamp;
        }

        if (!IsPrintable(character))
        {
            _invalid = true;
        }

        if (_buffer.Length >= MaximumLength)
        {
            _invalid = true;
        }

        if (!_invalid)
        {
            _buffer.Append(character);
        }

        _lastCharacterTimestamp = timestamp;
        return completed;
    }

    /// <summary>Ends the current value on Enter or Tab.</summary>
    public string? Complete(long timestamp)
    {
        return HasBufferedInput ? CompleteCurrent(timestamp) : null;
    }

    /// <summary>Ends a value after the scanner has been idle for the configured timeout.</summary>
    public string? CompleteAfterInactivity(long timestamp)
    {
        if (_lastCharacterTimestamp is not { } lastCharacterTimestamp
            || ElapsedMilliseconds(lastCharacterTimestamp, timestamp) < InactivityTimeoutMilliseconds)
        {
            return null;
        }

        var completionTimestamp = AddMilliseconds(lastCharacterTimestamp, InactivityTimeoutMilliseconds);
        return CompleteCurrent(completionTimestamp);
    }

    /// <summary>Clears only a partial value; duplicate suppression remains in effect.</summary>
    public void ResetPendingInput()
    {
        ClearCurrent();
    }

    private string? CompleteCurrent(long timestamp)
    {
        var value = _invalid ? null : _buffer.ToString();
        ClearCurrent();
        if (value is null || value.Length < MinimumLength || value.Length > MaximumLength)
        {
            return null;
        }

        var duplicate = string.Equals(value, _lastCompletedValue, StringComparison.Ordinal)
            && ElapsedMilliseconds(_lastCompletedTimestamp, timestamp) < DuplicateWindowMilliseconds;

        // Refresh the deduplication window even when this completed read is ignored.
        _lastCompletedValue = value;
        _lastCompletedTimestamp = timestamp;
        return duplicate ? null : value;
    }

    private void ClearCurrent()
    {
        _buffer.Clear();
        _lastCharacterTimestamp = null;
        _invalid = false;
    }

    private bool IsPrintable(char character)
    {
        return char.GetUnicodeCategory(character) switch
        {
            UnicodeCategory.Control => false,
            UnicodeCategory.Format => false,
            UnicodeCategory.Surrogate => false,
            UnicodeCategory.PrivateUse => false,
            UnicodeCategory.OtherNotAssigned => false,
            UnicodeCategory.LineSeparator => false,
            UnicodeCategory.ParagraphSeparator => false,
            _ => true,
        };
    }

    private double ElapsedMilliseconds(long start, long end)
    {
        return (end - start) * 1000d / _timestampFrequency;
    }

    private long AddMilliseconds(long timestamp, int milliseconds)
    {
        return timestamp + (long)Math.Round(milliseconds * (double)_timestampFrequency / 1000d);
    }
}
