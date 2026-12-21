using System.Text;

namespace KryonDesk.Core.Agent;

// Buffer coalescing thread-safe dengan mode adaptive frame-pacing agar aliran streaming halus 60 FPS
public sealed class StreamingDeltaBuffer
{
    private readonly object _sync = new();
    private readonly List<(bool IsReasoning, StringBuilder Buffer)> _chunks = [];
    private bool _flushScheduled;

    public bool HasPending
    {
        get
        {
            lock (_sync)
            {
                return _chunks.Count > 0;
            }
        }
    }

    // Mengembalikan true hanya ketika caller perlu menjadwalkan flush baru ke UI thread
    public bool AppendText(string? delta) => Append(isReasoning: false, delta);

    // Mengembalikan true hanya ketika caller perlu menjadwalkan flush baru ke UI thread
    public bool AppendReasoning(string? delta) => Append(isReasoning: true, delta);

    private bool Append(bool isReasoning, string? delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return false;
        }

        lock (_sync)
        {
            if (_chunks.Count > 0 && _chunks[^1].IsReasoning == isReasoning)
            {
                _chunks[^1].Buffer.Append(delta);
            }
            else
            {
                _chunks.Add((isReasoning, new StringBuilder(delta)));
            }

            if (_flushScheduled)
            {
                return false;
            }

            _flushScheduled = true;
            return true;
        }
    }

    // Mengambil potongan adaptif per frame (halus saat burst kecil, cepat mengejar saat burst besar) tanpa memotong surrogate pair
    public IReadOnlyList<(bool IsReasoning, string Delta)> TakeAdaptiveFrame(
        int minChars = 2,
        int maxChars = 160,
        double catchUpFraction = 0.42)
    {
        lock (_sync)
        {
            if (_chunks.Count == 0)
            {
                _flushScheduled = false;
                return [];
            }

            var totalPending = 0;
            foreach (var chunk in _chunks)
            {
                totalPending += chunk.Buffer.Length;
            }

            var budget = Math.Clamp((int)Math.Ceiling(totalPending * catchUpFraction), minChars, maxChars);
            var remaining = budget;
            var result = new List<(bool IsReasoning, string Delta)>();

            while (remaining > 0 && _chunks.Count > 0)
            {
                var head = _chunks[0];
                var sb = head.Buffer;

                if (sb.Length <= remaining)
                {
                    result.Add((head.IsReasoning, sb.ToString()));
                    remaining -= sb.Length;
                    _chunks.RemoveAt(0);
                }
                else
                {
                    var take = remaining;
                    // Hindari memotong UTF-16 surrogate pair (mis. emoji) di tengah karakter
                    if (take > 0 && take < sb.Length && char.IsHighSurrogate(sb[take - 1]))
                    {
                        take++;
                    }

                    var slice = sb.ToString(0, take);
                    sb.Remove(0, take);
                    result.Add((head.IsReasoning, slice));
                    remaining = 0;
                }
            }

            if (_chunks.Count == 0)
            {
                _flushScheduled = false;
            }

            return result;
        }
    }

    public IReadOnlyList<(bool IsReasoning, string Delta)> Drain()
    {
        lock (_sync)
        {
            _flushScheduled = false;
            if (_chunks.Count == 0)
            {
                return [];
            }

            var result = new List<(bool IsReasoning, string Delta)>(_chunks.Count);
            foreach (var chunk in _chunks)
            {
                result.Add((chunk.IsReasoning, chunk.Buffer.ToString()));
            }

            _chunks.Clear();
            return result;
        }
    }
}
