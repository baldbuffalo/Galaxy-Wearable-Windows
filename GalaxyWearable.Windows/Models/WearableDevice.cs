using GalaxyWearable.Windows.Services;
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
    public string SignalText => SignalStrength is short value ? $"{value} dBm" : "Unknown signal";
    public string ConnectableText => SignalStrength is null ? "Saved in Windows Bluetooth devices" : IsConnectable ? "Nearby via Bluetooth" : "Advertising only";

    public BitmapImage? ProductImage => WearableImageCatalog.GetForDevice(Name);

    public string ProductImageDescription => Name;
}
