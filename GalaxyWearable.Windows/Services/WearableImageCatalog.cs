using Microsoft.UI.Xaml.Media.Imaging;

namespace GalaxyWearable.Windows.Services;

/// <summary>
/// App-wide image catalogue. Every registered image starts loading in the
/// background when PreloadAll is called during application startup.
/// </summary>
public static class WearableImageCatalog
{
    private sealed record ImageDefinition(
        string Key,
        string Uri,
        IReadOnlyList<string>? DeviceNameMarkers = null);

    // Register every image used by the app here, not only wearable product
    // images. All entries are preloaded at startup. DeviceNameMarkers is only
    // needed when an image should be selected automatically for a device card.
    // Images for other UI features can be retrieved by their Key with Get().
    private static readonly ImageDefinition[] Definitions =
    {
        new(
            "galaxy-fit3",
            "https://images.samsung.com/is/image/samsung/p6pim/ae/sm-r390nzaamea/gallery/ae-galaxy-fit3-r390-sm-r390nzaamea-539783176?$1164_776_PNG$=",
            new[] { "Fit3", "SM-R390" })
    };

    // Keep one BitmapImage per entry so startup preloading and UI rendering
    // share the same asynchronous download and decoded image.
    private static readonly Dictionary<string, BitmapImage> LoadedImages =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Starts loading every registered app image. Call on the UI thread after
    /// WinUI initialization. Downloads continue asynchronously and do not block
    /// window startup, Bluetooth scanning, or device-card creation.
    /// </summary>
    public static void PreloadAll()
    {
        foreach (var definition in Definitions)
            _ = GetOrCreateImage(definition);
    }

    /// <summary>
    /// Gets a preloaded image by its catalogue key. Use this for any app image
    /// that is not automatically associated with a wearable device name.
    /// </summary>
    public static BitmapImage? Get(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        var definition = Definitions.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase));

        return definition is null ? null : GetOrCreateImage(definition);
    }

    /// <summary>
    /// Gets the preloaded image associated with a wearable name.
    /// Returns null when no device-specific image is registered.
    /// </summary>
    public static BitmapImage? GetForDevice(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return null;

        var normalizedName = deviceName.Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase);
        var definition = Definitions.FirstOrDefault(candidate =>
            candidate.DeviceNameMarkers?.Any(marker =>
                normalizedName.Contains(
                    marker.Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase),
                    StringComparison.OrdinalIgnoreCase)) == true);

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
