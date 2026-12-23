using System.Text;

namespace KryonDesk.Core.Agent;

// Buffer coalescing thread-safe dengan mode adaptive & velocity-smoothed frame-pacing agar aliran streaming halus 60 FPS
public sealed class StreamingDeltaBuffer
{
    private readonly object _sync = new();
    private readonly List<(bool IsReasoning, StringBuilder Buffer)> _chunks = [];
    private bool _flushScheduled;
    private double _smoothedCharsPerFrame;
    private double _fractionalCarry;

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

    // Mode halus (velocity-smoothed) untuk UI 60 FPS: mencegah burst besar langsung loncat 1 paragraf lalu berhenti mendadak
    public IReadOnlyList<(bool IsReasoning, string Delta)> TakeSmoothFrame(
        double minChars = 1.5,
        int maxChars = 42,
        double targetFraction = 0.14,
        double smoothingFactor = 0.24)
    {
        lock (_sync)
        {
            if (_chunks.Count == 0)
            {
                _flushScheduled = false;
                _smoothedCharsPerFrame *= 0.65;
                if (_smoothedCharsPerFrame < 0.5)
                {
                    _smoothedCharsPerFrame = 0;
                }
                _fractionalCarry = 0;
                return [];
            }

            var totalPending = 0;
            foreach (var chunk in _chunks)
            {
                totalPending += chunk.Buffer.Length;
            }

            // Naikkan batas atas secara bertahap hanya jika antrean sangat besar (mis. blok kode panjang) agar tidak tertinggal jauh
            var effectiveMax = totalPending > 400
                ? Math.Min(96, maxChars + (totalPending - 400) / 14)
                : maxChars;

            var targetRate = Math.Clamp(totalPending * targetFraction, minChars, effectiveMax);
            if (_smoothedCharsPerFrame < minChars)
            {
                // Ramp-in lembut pada frame awal agar teks mulai mengalir halus dan tidak langsung memuntahkan puluhan karakter sekaligus
                _smoothedCharsPerFrame = Math.Min(targetRate, Math.Max(minChars * 2.0, 3.0));
            }
            else
            {
                _smoothedCharsPerFrame += (targetRate - _smoothedCharsPerFrame) * smoothingFactor;
            }

            _fractionalCarry += _smoothedCharsPerFrame;
            var budget = Math.Max(1, (int)Math.Floor(_fractionalCarry));
            _fractionalCarry -= budget;
            budget = Math.Min(budget, totalPending);

            return ConsumeBudgetLocked(budget, alignSoftBoundaries: true);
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
            return ConsumeBudgetLocked(budget, alignSoftBoundaries: false);
        }
    }

    private IReadOnlyList<(bool IsReasoning, string Delta)> ConsumeBudgetLocked(int budget, bool alignSoftBoundaries)
    {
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

                if (alignSoftBoundaries && take >= 3)
                {
                    // Bila batas kata (spasi/baris baru) hanya berjarak 1-2 karakter ke depan, selesaikan kata agar tidak patah-patah
                    var lookaheadLimit = Math.Min(sb.Length, take + 2);
                    for (var probe = take; probe < lookaheadLimit; probe++)
                    {
                        var ch = sb[probe];
                        if (ch == ' ' || ch == '\n')
                        {
                            take = probe + 1;
                            break;
                        }
                    }
                }

                // Hindari memotong UTF-16 surrogate pair (mis. emoji) di tengah karakter
                if (take > 0 && take < sb.Length && char.IsHighSurrogate(sb[take - 1]))
                {
                    take++;
                }

                // Hindari memotong CRLF atau delimiter Markdown ganda (** / ``) yang bisa memicu flicker satu frame
                if (alignSoftBoundaries && take > 0 && take < sb.Length)
                {
                    var prev = sb[take - 1];
                    var next = sb[take];
                    if ((prev == '\r' && next == '\n') ||
                        (prev == '*' && next == '*') ||
                        (prev == '`' && next == '`'))
                    {
                        take++;
                    }
                }

                take = Math.Min(take, sb.Length);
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

    public IReadOnlyList<(bool IsReasoning, string Delta)> Drain()
    {
        lock (_sync)
        {
            _flushScheduled = false;
            _smoothedCharsPerFrame = 0;
            _fractionalCarry = 0;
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
