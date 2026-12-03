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

    // One shared BitmapImage is loaded once when the app starts, rather than
    // creating a new remote image request every time a device card is refreshed.
    private static readonly Lazy<Task<BitmapImage?>> Fit3ProductImage =
        new(LoadFit3ProductImageAsync);

    public string SignalText => SignalStrength is short value ? $"{value} dBm" : "Unknown signal";
    public string ConnectableText => SignalStrength is null ? "Saved in Windows Bluetooth devices" : IsConnectable ? "Nearby via Bluetooth" : "Advertising only";

    private bool IsFit3 =>
        Name.Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Contains("Fit3", StringComparison.OrdinalIgnoreCase)
        || Name.Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Contains("SM-R390", StringComparison.OrdinalIgnoreCase);

    public bool HasProductImage => IsFit3;

    public static Task PreloadProductImagesAsync() => Fit3ProductImage.Value;

    private static Task<BitmapImage?> LoadFit3ProductImageAsync()
    {
        var completion = new TaskCompletionSource<BitmapImage?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var image = new BitmapImage();

        image.ImageOpened += (_, _) => completion.TrySetResult(image);
        image.ImageFailed += (_, _) => completion.TrySetResult(null);
        image.UriSource = new Uri(Fit3ImageUri);

        return completion.Task;
    }

    public BitmapImage? ProductImage =>
        IsFit3 && Fit3ProductImage.IsValueCreated
            && Fit3ProductImage.Value.IsCompletedSuccessfully
                ? Fit3ProductImage.Value.Result
                : null;

    public string ProductImageDescription => Name;
}
