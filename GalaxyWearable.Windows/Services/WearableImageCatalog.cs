using Microsoft.UI.Xaml.Media.Imaging;

namespace GalaxyWearable.Windows.Services;

/// <summary>
/// Central catalogue of product images used by wearable device cards.
/// Every registered image begins loading when PreloadAll is called at app startup.
/// </summary>
public static class WearableImageCatalog
{
    private sealed record ImageDefinition(
        string Key,
        string Uri,
        IReadOnlyList<string> DeviceNameMarkers);

    // Add future wearable images here. Each entry is preloaded automatically
    // at startup and selected by one of its device-name markers.
    private static readonly ImageDefinition[] Definitions =
    {
        new(
            "galaxy-fit3",
            "https://images.samsung.com/is/image/samsung/p6pim/ae/sm-r390nzaamea/gallery/ae-galaxy-fit3-r390-sm-r390nzaamea-539783176?$1164_776_PNG$=",
            new[] { "Fit3", "SM-R390" })
    };

    // Keep one BitmapImage per catalogue entry so startup preloading and card
    // rendering share the same asynchronous image download and decoded image.
    private static readonly Dictionary<string, BitmapImage> LoadedImages =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Starts loading every registered image. Call on the UI thread after WinUI
    /// initialization. Downloads continue asynchronously and never block scanning.
    /// </summary>
    public static void PreloadAll()
    {
        foreach (var definition in Definitions)
            _ = GetOrCreateImage(definition);
    }

    /// <summary>
    /// Gets the already-preloaded image associated with a wearable name.
    /// Returns null when the catalogue has no matching image.
    /// </summary>
    public static BitmapImage? GetForDevice(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return null;

        var normalizedName = deviceName.Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase);
        var definition = Definitions.FirstOrDefault(candidate =>
            candidate.DeviceNameMarkers.Any(marker =>
                normalizedName.Contains(
                    marker.Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase),
                    StringComparison.OrdinalIgnoreCase)));

        return definition is null ? null : GetOrCreateImage(definition);
    }

    private static BitmapImage GetOrCreateImage(ImageDefinition definition)
    {
        if (LoadedImages.TryGetValue(definition.Key, out var existing))
            return existing;

        var image = new BitmapImage(new Uri(definition.Uri));
        LoadedImages.Add(definition.Key, image);
        return image;
    }
}
