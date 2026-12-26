namespace KryonDesk.Core.Agent;

// Perhitungan jendela pesan (Reverse Infinite Scroll + Sliding Window) agar percakapan panjang tetap ringan & posisi scroll tidak melompat
public static class ChatMessageWindowHelper
{
    public const int DefaultInitialWindowSize = 30;
    public const int DefaultLoadBatchSize = 20;
    public const int DefaultMaxActiveWindowSize = 45;
    public const int DefaultTrimTargetSize = 30;
    public const double TopLoadThresholdPx = 80.0;

    // Hitung indeks awal pada daftar penuh pesan saat sesi baru dibuka atau disinkronkan ulang
    public static int ComputeInitialWindowStart(int totalMessages, int initialWindowSize = DefaultInitialWindowSize)
    {
        if (totalMessages <= 0 || initialWindowSize <= 0)
        {
            return 0;
        }

        return Math.Max(0, totalMessages - initialWindowSize);
    }

    // Hitung rentang batch pesan lama yang perlu dimuat saat user scroll mendekati bagian atas
    public static (int NewStartIndex, int CountToLoad) ComputePrependRange(
        int currentStartIndex,
        int batchSize = DefaultLoadBatchSize)
    {
        if (currentStartIndex <= 0 || batchSize <= 0)
        {
            return (Math.Max(0, currentStartIndex), 0);
        }

        var count = Math.Min(currentStartIndex, batchSize);
        return (currentStartIndex - count, count);
    }

    // Hitung jumlah pesan teratas yang aman dilepas dari UI saat jendela aktif melebihi batas (sliding window)
    public static int ComputeTrimCount(
        int loadedMessageCount,
        bool isAutoScrollPinned,
        bool isGenerating,
        bool isLoadingEarlier,
        bool forceToTarget = false,
        int maxActiveWindowSize = DefaultMaxActiveWindowSize,
        int trimTargetSize = DefaultTrimTargetSize)
    {
        if (!isAutoScrollPinned || isGenerating || isLoadingEarlier || loadedMessageCount <= 0)
        {
            return 0;
        }

        var safeTarget = Math.Max(1, trimTargetSize);
        var threshold = forceToTarget ? safeTarget : Math.Max(safeTarget, maxActiveWindowSize);
        if (loadedMessageCount <= threshold)
        {
            return 0;
        }

        return loadedMessageCount - safeTarget;
    }

    // Pertahankan posisi pesan yang sedang dibaca (scroll anchoring) setelah batch pesan lama disisipkan di atas
    public static double ComputeAnchoredOffsetY(
        double previousOffsetY,
        double previousExtentHeight,
        double newExtentHeight,
        double viewportHeight)
    {
        var deltaExtent = newExtentHeight - previousExtentHeight;
        var maxOffset = Math.Max(0.0, newExtentHeight - viewportHeight);
        var target = previousOffsetY + deltaExtent;
        return Math.Clamp(target, 0.0, maxOffset);
    }

    // Tentukan apakah posisi scroll saat ini perlu memicu pemuatan pesan lama otomatis
    public static bool ShouldTriggerLoadEarlier(
        double offsetY,
        double offsetDeltaY,
        bool hasEarlierMessages,
        bool isLoadingEarlier,
        bool isManualUserScroll,
        double topThresholdPx = TopLoadThresholdPx)
    {
        if (!hasEarlierMessages || isLoadingEarlier || !isManualUserScroll)
        {
            return false;
        }

        return offsetDeltaY < -0.5 && offsetY <= topThresholdPx;
    }

    // Lepas seluruh item dari koleksi UI lebih dulu sebelum memanggil Dispose agar binding (seperti Bitmap) tidak mengakses resource disposed
    public static int ClearAndDispose<T>(IList<T> items) where T : IDisposable
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return 0;
        }

        var snapshot = new List<T>(items);
        items.Clear();

        var disposedCount = 0;
        for (var i = 0; i < snapshot.Count; i++)
        {
            try
            {
                snapshot[i].Dispose();
                disposedCount++;
            }
            catch
            {
                // Lanjutkan membersihkan sisa item meski satu item gagal dispose
            }
        }

        return disposedCount;
    }

    // Hapus N item teratas dari koleksi dan dispose setelah dilepas dari visual tree
    public static int RemoveLeadingAndDispose<T>(IList<T> items, int count) where T : IDisposable
    {
        ArgumentNullException.ThrowIfNull(items);
        var toRemove = Math.Min(Math.Max(0, count), items.Count);
        if (toRemove <= 0)
        {
            return 0;
        }

        var removed = new List<T>(toRemove);
        for (var i = 0; i < toRemove; i++)
        {
            removed.Add(items[0]);
            items.RemoveAt(0);
        }

        var disposedCount = 0;
        for (var i = 0; i < removed.Count; i++)
        {
            try
            {
                removed[i].Dispose();
                disposedCount++;
            }
            catch
            {
                // Lanjutkan membersihkan sisa item meski satu item gagal dispose
            }
        }

        return disposedCount;
    }
}
