using KryonDesk.Core.Models;
using KryonDesk.Core.Storage;

namespace KryonDesk.Core.SystemServices;

// Penyimpanan dan validasi batas posisi/ukuran window portable terhadap monitor aktif
public sealed class WindowStateService
{
    private readonly PortablePaths _paths;

    public WindowStateService(PortablePaths paths)
    {
        _paths = paths;
    }

    public WindowState Load()
        => JsonFileStore.LoadOrDefault(_paths.WindowStateFile, () => new WindowState());

    public void Save(WindowState state)
        => JsonFileStore.SaveAtomic(_paths.WindowStateFile, state);

    public static WindowState ClampToVirtualBounds(WindowState state, double minX, double minY, double maxX, double maxY)
    {
        var width = Math.Clamp(state.Width <= 0 ? 1360 : state.Width, 920, Math.Max(920, maxX - minX));
        var height = Math.Clamp(state.Height <= 0 ? 840 : state.Height, 600, Math.Max(600, maxY - minY));
        var x = Math.Clamp(state.X, minX, Math.Max(minX, maxX - width));
        var y = Math.Clamp(state.Y, minY, Math.Max(minY, maxY - height));

        return new WindowState
        {
            X = x,
            Y = y,
            Width = width,
            Height = height,
            IsMaximized = state.IsMaximized
        };
    }
}
