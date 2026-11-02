using System.Globalization;

namespace SmartTrack.ClientCore.Scanning;

public sealed record ImageMatchState(long Revision, int? Number, string Status, PreviewImage? Image);

/// <summary>Display-only matching. Uses monotonic time and has no dependency on scan processing.</summary>
public sealed class ImageNumberMatcher : IDisposable
{
    public const int MaxImages = 30;
    public const long MaxBufferBytes = 60L * 1024 * 1024;
    private readonly TimeProvider _time;
    private readonly int _timeout;
    private readonly string _numberField;
    private readonly object _gate = new();
    private readonly LinkedList<Entry> _buffer = new();
    private long _bytes;
    private long _revision;
    private long _resultAt;
    private string _matchedText = "";
    private bool _waiting;
    private bool _disposed;
    private sealed record Entry(int Number, PreviewImage Image, long At);

    public ImageNumberMatcher(string numberField, int timeoutMilliseconds, TimeProvider? time = null)
    {
        _numberField = numberField;
        _timeout = timeoutMilliseconds;
        _time = time ?? TimeProvider.System;
    }

    public ImageMatchState Current { get; private set; } = new(0, null, "Waiting for a scan result", null);

    public (int Count, long Bytes) BufferSize
    {
        get
        {
            lock (_gate)
            {
                return (_buffer.Count, _bytes);
            }
        }
    }

    public static int? ParseNumber(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Any(c => c is < '0' or > '9'))
        {
            return null;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    public static int? FileNumber(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var start = name.Length;
        while (start > 0 && name[start - 1] is >= '0' and <= '9')
        {
            start--;
        }

        return start == name.Length ? null : ParseNumber(name[start..]);
    }

    public ImageMatchState Result(IReadOnlyList<CameraField> fields, string barcode, DateTimeOffset scanAt)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return Current;
            }

            Expire();
            var values = fields.Where(f => f.Name == _numberField).ToArray();
            var number = values.Length == 1 ? ParseNumber(values[0].Value) : null;
            _revision++;
            _waiting = number is not null;
            _resultAt = _time.GetTimestamp();
            var shortBarcode = barcode.Length > 64 ? barcode[..64] + "..." : barcode;
            _matchedText = $"Image #{number} · scan {scanAt.LocalDateTime:HH:mm:ss} · {shortBarcode}";
            Current = new(_revision, number, number is null ? "No image number in this result" : $"Waiting for image #{number}...", null);
            if (number is not null)
            {
                var entry = _buffer.LastOrDefault(e => e.Number == number);
                if (entry is not null)
                {
                    RemoveNumber(number.Value);
                    Match(entry.Image);
                }
            }

            return Current;
        }
    }

    public ImageMatchState Image(PreviewImage image)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return Current;
            }

            Expire();
            var number = FileNumber(image.FileName);
            if (number is null || image.Bytes.LongLength > FolderImageSource.MaxBytes)
            {
                return Current;
            }

            RemoveNumber(number.Value);
            if (_waiting && Current.Number == number)
            {
                Match(image);
            }
            else if (Current.Number == number && Current.Image is null)
            {
                // Arrived after the wait for the result still shown: the same number, so still its image.
                Match(image, late: true);
            }
            else
            {
                _buffer.AddLast(new Entry(number.Value, image, _time.GetTimestamp()));
                _bytes += image.Bytes.LongLength;
                while (_buffer.Count > MaxImages || _bytes > MaxBufferBytes)
                {
                    RemoveFirst();
                }
            }

            return Current;
        }
    }

    public ImageMatchState Poll()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                Expire();
            }

            return Current;
        }
    }

    private void Match(PreviewImage image, bool late = false)
    {
        _waiting = false;
        Current = new(_revision, Current.Number, late ? _matchedText + " · arrived late" : _matchedText, image);
    }

    private void Expire()
    {
        while (_buffer.First is { } first && _time.GetElapsedTime(first.Value.At) >= TimeSpan.FromSeconds(30))
        {
            RemoveFirst();
        }

        if (_waiting && _time.GetElapsedTime(_resultAt) >= TimeSpan.FromMilliseconds(_timeout))
        {
            _waiting = false;
            Current = new(_revision, Current.Number, $"Image #{Current.Number} not received", null);
        }
    }

    private void RemoveFirst()
    {
        _bytes -= _buffer.First!.Value.Image.Bytes.LongLength;
        _buffer.RemoveFirst();
    }

    private void RemoveNumber(int number)
    {
        var node = _buffer.First;
        while (node is not null)
        {
            var next = node.Next;
            if (node.Value.Number == number)
            {
                _bytes -= node.Value.Image.Bytes.LongLength;
                _buffer.Remove(node);
            }

            node = next;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _waiting = false;
            _buffer.Clear();
            _bytes = 0;
            Current = new(++_revision, null, "Preview closed", null);
        }
    }
}
