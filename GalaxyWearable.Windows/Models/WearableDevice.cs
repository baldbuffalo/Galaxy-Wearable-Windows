using Microsoft.UI.Xaml.Media.Imaging;

namespace GalaxyWearable.Windows.Models;

public sealed record WearableDevice(
    string Name,
    string Id,
    string Address,
    short? SignalStrength,
    bool IsConnectable,
    DateTimeOffset LastSeen,
    string? DeviceInformationId = null)
{
    private const string Fit3ImageUri =
        "https://images.samsung.com/is/image/samsung/p6pim/ae/sm-r390nzaamea/gallery/ae-galaxy-fit3-r390-sm-r390nzaamea-539783176?$1164_776_PNG$=";

    // The same image instance is started at app launch and then bound to the card.
    // Image keeps its normal asynchronous loading behavior; discovery never waits for it.
    private static readonly Lazy<BitmapImage> Fit3ProductImage =
        new(() => new BitmapImage(new Uri(Fit3ImageUri)));

    public string SignalText => SignalStrength is short value ? $"{value} dBm" : "Unknown signal";
    public string ConnectableText => SignalStrength is null ? "Saved in Windows Bluetooth devices" : IsConnectable ? "Nearby via Bluetooth" : "Advertising only";

    private bool IsFit3
    {
        get
        {
            var normalizedName = Name.Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase);
            return normalizedName.Contains("Fit3", StringComparison.OrdinalIgnoreCase)
                || normalizedName.Contains("SM-R390", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void PreloadProductImages()
    {
        // Accessing Value constructs the BitmapImage and starts its download.
        // Called from the UI thread after WinUI has initialized.
        _ = Fit3ProductImage.Value;
    }

    public BitmapImage? ProductImage => IsFit3 ? Fit3ProductImage.Value : null;

    public string ProductImageDescription => Name;
}
