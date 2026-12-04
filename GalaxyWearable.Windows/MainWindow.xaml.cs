using GalaxyWearable.Windows.Models;
using GalaxyWearable.Windows.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using global::Windows.Devices.Radios;
using global::Windows.Devices.Enumeration;
using System.Runtime.InteropServices;

namespace GalaxyWearable.Windows;

public sealed partial class MainWindow : Window
{
    private readonly BluetoothDiscoveryService _discovery = new();
    private readonly BluetoothConnectionService _connection = new();
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Dictionary<string, WearableDevice> _devices = new();
    private readonly HashSet<string> _pairingDeviceIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _isRefreshingDevices;
    private string? _connectingDeviceId;
    private string? _connectedDeviceId;
    private string? _connectionLostDeviceId;
    private bool _isClosed;

    private sealed record SavedWearableConnection(string Address, string? DeviceInformationId, string Name);

    private static string SavedConnectionPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GalaxyWearable", "saved-wearable.json");

    private static string OobeAgreementAcceptedPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GalaxyWearable", "fit3-oobe-agreement-accepted.txt");

    public MainWindow()
    {
        InitializeComponent();
        EnsureDesktopShortcut();
        SystemBackdrop = new MicaBackdrop();
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _connection.ConfirmOobeUserAgreementAsync = ConfirmFit3UserAgreementAsync;
        // Start every registered app image loading in the background.
        WearableImageCatalog.PreloadAll();
        _discovery.DevicesChanged += Discovery_DevicesChanged;
        _connection.ConnectionStateChanged += Connection_ConnectionStateChanged;
        Closed += async (_, _) =>
        {
            _isClosed = true;
            _discovery.DevicesChanged -= Discovery_DevicesChanged;
            _connection.ConnectionStateChanged -= Connection_ConnectionStateChanged;
            _discovery.Dispose();

            try
            {
                await _connection.DisposeAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"BLE shutdown cleanup failed: {ex}");
                _connection.Dispose();
            }
        };

        // Windows retains the actual Bluetooth bond. The app stores only the
        // selected Windows device identity/address so it can reopen that bond.
        _dispatcherQueue.TryEnqueue(() => _ = TryReconnectSavedWearableAsync());
    }



    private async Task<bool> ConfirmFit3UserAgreementAsync()
    {
        try
        {
            if (File.Exists(OobeAgreementAcceptedPath)
                && string.Equals(File.ReadAllText(OobeAgreementAcceptedPath).Trim(), "accepted", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read Fit3 setup agreement state: {ex}");
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = "Complete Galaxy Fit3 setup?",
                    Content = "The final documented Fit3 setup step sends a user-agreement acknowledgement to the band. This app cannot display Samsung's original agreement text. Continue with this setup step?",
                    PrimaryButtonText = "Continue",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = MainPage.XamlRoot
                };

                var result = await dialog.ShowAsync();
                var accepted = result == ContentDialogResult.Primary;
                if (accepted)
                {
                    var directory = Path.GetDirectoryName(OobeAgreementAcceptedPath)!;
                    Directory.CreateDirectory(directory);
                    File.WriteAllText(OobeAgreementAcceptedPath, "accepted");
                }

                completion.TrySetResult(accepted);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Fit3 setup agreement prompt failed: {ex}");
                completion.TrySetResult(false);
            }
        }))
        {
            completion.TrySetResult(false);
        }

        return await completion.Task;
    }

    private static void EnsureDesktopShortcut()
    {
        // Shell automation must not run synchronously during WinUI window construction.
        // Use an STA worker so COM initialization/cleanup cannot interfere with XAML startup.
        try
        {
            var shortcutThread = new Thread(CreateDesktopShortcut)
            {
                IsBackground = true,
                Name = "Galaxy Wearable desktop shortcut"
            };
            shortcutThread.SetApartmentState(ApartmentState.STA);
            shortcutThread.Start();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not schedule desktop shortcut creation: {ex}");
        }
    }

    private static void CreateDesktopShortcut()
    {
        object? shellObject = null;
        object? shortcutObject = null;

        try
        {
            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
                return;

            var desktopDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktopDirectory) || !Directory.Exists(desktopDirectory))
                return;

            var shortcutPath = Path.Combine(desktopDirectory, "Galaxy Wearable.lnk");
            // Respect a shortcut the user already has rather than overwriting custom settings.
            if (File.Exists(shortcutPath))
                return;

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
                return;

            shellObject = Activator.CreateInstance(shellType);
            if (shellObject is null)
                return;

            dynamic shell = shellObject;
            shortcutObject = shell.CreateShortcut(shortcutPath);
            dynamic shortcut = shortcutObject;
            shortcut.TargetPath = executablePath;
            shortcut.WorkingDirectory = Path.GetDirectoryName(executablePath) ?? desktopDirectory;
            shortcut.Description = "Open Galaxy Wearable for Windows";
            shortcut.IconLocation = executablePath + ",0";
            shortcut.Save();
        }
        catch (Exception ex)
        {
            // Desktop shortcut creation is a convenience, not a reason to prevent
            // the wearable app from opening (for example, if script-host COM is disabled).
            System.Diagnostics.Debug.WriteLine($"Desktop shortcut creation failed: {ex}");
        }
        finally
        {
            // COM cleanup is best-effort and must never terminate app startup.
            try
            {
                if (shortcutObject is not null && Marshal.IsComObject(shortcutObject))
                    Marshal.FinalReleaseComObject(shortcutObject);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Shortcut COM cleanup failed: {ex}");
            }

            try
            {
                if (shellObject is not null && Marshal.IsComObject(shellObject))
                    Marshal.FinalReleaseComObject(shellObject);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Shell COM cleanup failed: {ex}");
            }
        }
    }

    private string? _pendingUpdatePath;
    private string? _pendingUpdateUrl;
    private string? _pendingUpdateSha256;

    private async void OpenUpdates_Click(object sender, RoutedEventArgs e)
    {
        MainPage.Visibility = Visibility.Collapsed;
        UpdatesPage.Visibility = Visibility.Visible;
        if (UpdateStatusText.Text.StartsWith("Select Check", StringComparison.Ordinal))
            await CheckForUpdatesAsync();
    }

    private void BackFromUpdates_Click(object sender, RoutedEventArgs e)
    {
        UpdatesPage.Visibility = Visibility.Collapsed;
        MainPage.Visibility = Visibility.Visible;
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync();

    private async Task CheckForUpdatesAsync()
    {
        CheckUpdatesButton.IsEnabled = false;
        UpdateButton.Visibility = Visibility.Collapsed;
        UpdateStatusText.Text = "Checking for updates…";
        try
        {
            if (!string.IsNullOrWhiteSpace(_pendingUpdatePath) && File.Exists(_pendingUpdatePath))
                File.Delete(_pendingUpdatePath);
            _pendingUpdatePath = null;
            _pendingUpdateUrl = null;
            _pendingUpdateSha256 = null;

            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Galaxy-Wearable-Windows-Updater");
            using var response = await client.GetAsync(
                "https://api.github.com/repos/baldbuffalo/Galaxy-Wearable-Windows/releases/latest",
                HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            var tag = json.RootElement.TryGetProperty("tag_name", out var tagElement)
                ? tagElement.GetString()
                : null;
            if (tag is null
                || !tag.StartsWith("build-", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(tag.AsSpan("build-".Length), out var releaseBuild))
                throw new InvalidDataException("The latest release has an unexpected version tag.");

            var currentBuild = typeof(MainWindow).Assembly.GetName().Version?.Build ?? 0;
            if (releaseBuild <= currentBuild)
            {
                UpdateStatusText.Text = "You're using the latest version.";
                return;
            }

            if (!json.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The latest GitHub release has no downloadable assets.");

            var asset = assets.EnumerateArray()
                .FirstOrDefault(x => x.TryGetProperty("name", out var name)
                    && string.Equals(name.GetString(), "GalaxyWearable.Windows.exe", StringComparison.OrdinalIgnoreCase));
            if (asset.ValueKind == JsonValueKind.Undefined
                || !asset.TryGetProperty("browser_download_url", out var urlElement)
                || string.IsNullOrWhiteSpace(urlElement.GetString()))
                throw new InvalidDataException("The latest release has no GalaxyWearable.Windows.exe asset.");

            var candidateUrl = urlElement.GetString();
            if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out var updateUri)
                || updateUri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(updateUri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                || !updateUri.AbsolutePath.StartsWith(
                    "/baldbuffalo/Galaxy-Wearable-Windows/releases/download/",
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update URL is not a trusted HTTPS release asset for this repository.");

            _pendingUpdateUrl = updateUri.AbsoluteUri;
            if (asset.TryGetProperty("digest", out var digestElement))
            {
                var digest = digestElement.GetString();
                if (!string.IsNullOrWhiteSpace(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    _pendingUpdateSha256 = digest["sha256:".Length..];
            }

            UpdateStatusText.Text = $"Build {releaseBuild} is available. Select Update now to download and install it.";
            UpdateButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Couldn't check for updates: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"Update check error: {ex}");
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_pendingUpdateUrl))
        {
            UpdateStatusText.Text = "Check for updates again before installing.";
            UpdateButton.Visibility = Visibility.Collapsed;
            return;
        }

        var currentPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentPath) || !File.Exists(currentPath))
        {
            UpdateStatusText.Text = "Couldn't locate the app executable.";
            return;
        }

        UpdateButton.IsEnabled = false;
        CheckUpdatesButton.IsEnabled = false;
        UpdateStatusText.Text = "Downloading update… the app package is large, so this may take a while.";
        string? temporaryDownload = null;
        try
        {
            const long maxInstallerBytes = 500L * 1024 * 1024;
            var folder = Path.Combine(Path.GetTempPath(), "GalaxyWearableWindowsUpdate");
            Directory.CreateDirectory(folder);
            temporaryDownload = Path.Combine(folder, $"GalaxyWearable.Windows.{Guid.NewGuid():N}.download");

            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Galaxy-Wearable-Windows-Updater");
            using (var response = await client.GetAsync(_pendingUpdateUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long contentLength
                    && (contentLength < 10L * 1024 * 1024 || contentLength > maxInstallerBytes))
                    throw new InvalidDataException($"The downloaded app size ({contentLength:N0} bytes) is outside the expected range.");

                await using var source = await response.Content.ReadAsStreamAsync();
                await using var destination = new FileStream(
                    temporaryDownload, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 128, useAsync: true);
                await source.CopyToAsync(destination);
                await destination.FlushAsync();
            }

            var downloadedInfo = new FileInfo(temporaryDownload);
            if (downloadedInfo.Length < 10L * 1024 * 1024 || downloadedInfo.Length > maxInstallerBytes)
                throw new InvalidDataException($"The downloaded app size ({downloadedInfo.Length:N0} bytes) is outside the expected range.");

            await using (var downloaded = File.OpenRead(temporaryDownload))
            {
                var header = new byte[2];
                if (await downloaded.ReadAsync(header) != 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
                    throw new InvalidDataException("The release asset is not a valid Windows executable.");
            }

            if (!string.IsNullOrWhiteSpace(_pendingUpdateSha256))
            {
                await using var downloaded = File.OpenRead(temporaryDownload);
                var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(downloaded));
                if (!string.Equals(actualHash, _pendingUpdateSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The downloaded executable failed GitHub's published SHA-256 digest check.");
            }

            _pendingUpdatePath = Path.Combine(folder, "GalaxyWearable.Windows.new.exe");
            File.Move(temporaryDownload, _pendingUpdatePath, overwrite: true);
            temporaryDownload = null;

            var scriptPath = Path.Combine(Path.GetTempPath(), $"GalaxyWearableUpdate-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(scriptPath, """
                param([int]$ProcessId, [string]$CurrentPath, [string]$DownloadedPath, [string]$ScriptPath)
                $ErrorActionPreference = 'Stop'
                while (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 300 }
                try {
                    Copy-Item -LiteralPath $DownloadedPath -Destination $CurrentPath -Force
                    Start-Process -FilePath $CurrentPath
                } catch {
                    Add-Type -AssemblyName PresentationFramework
                    [System.Windows.MessageBox]::Show("Update installation failed. Try moving the app to a writable folder. $($_.Exception.Message)", "Galaxy Wearable update")
                } finally {
                    Remove-Item -LiteralPath $DownloadedPath -Force -ErrorAction SilentlyContinue
                    Remove-Item -LiteralPath $ScriptPath -Force -ErrorAction SilentlyContinue
                }
                """);
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            };
            foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath,
                "-ProcessId", Environment.ProcessId.ToString(), "-CurrentPath", currentPath,
                "-DownloadedPath", _pendingUpdatePath, "-ScriptPath", scriptPath })
                psi.ArgumentList.Add(arg);

            if (System.Diagnostics.Process.Start(psi) is null)
                throw new InvalidOperationException("Windows did not start the update installer.");

            UpdateStatusText.Text = "Installing update and restarting…";
            Application.Current.Exit();
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Couldn't download or start the update: {ex.Message}";
            UpdateButton.IsEnabled = true;
            CheckUpdatesButton.IsEnabled = true;
            System.Diagnostics.Debug.WriteLine($"Update install error: {ex}");
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(temporaryDownload) && File.Exists(temporaryDownload))
            {
                try { File.Delete(temporaryDownload); }
                catch { /* Temp-file cleanup is best-effort. */ }
            }
        }
    }

    private void CompanionButton_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.Button button)
            button.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
    }

    private void CompanionButton_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.Button button)
            button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void CompanionButton_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.Button button)
            button.Background = (Brush)Application.Current.Resources["AccentFillColorSecondaryBrush"];
    }

    private void CompanionButton_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.Button button)
            button.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed)
            return;

        if (_discovery.IsScanning)
        {
            _discovery.Stop();
            ScanButton.Content = "Find devices";
            DiscoveryHint.Text = "Scanning stopped. Previously discovered devices remain listed.";
            return;
        }

        ScanButton.IsEnabled = false;
        DiscoveryHint.Text = "Starting Bluetooth scan…";

        try
        {
            var radios = await Radio.GetRadiosAsync();
            if (_isClosed)
                return;

            var bluetoothRadio = radios.FirstOrDefault(radio => radio.Kind == RadioKind.Bluetooth);

            if (bluetoothRadio is not null && bluetoothRadio.State != RadioState.On)
            {
                try
                {
                    await bluetoothRadio.SetStateAsync(RadioState.On);
                }
                catch
                {
                    // Windows may block programmatic radio changes for unpackaged desktop apps.
                }

                if (_isClosed)
                    return;

                radios = await Radio.GetRadiosAsync();
                if (_isClosed)
                    return;

                bluetoothRadio = radios.FirstOrDefault(radio => radio.Kind == RadioKind.Bluetooth);
            }

            if (bluetoothRadio is null || bluetoothRadio.State != RadioState.On)
            {
                ScanButton.Content = "Find devices";
                DiscoveryHint.Text = "Bluetooth scanning is currently unavailable.";
                return;
            }

            await _discovery.StartAsync();
            if (_isClosed)
            {
                _discovery.Stop();
                return;
            }

            if (_discovery.IsScanning)
            {
                ScanButton.Content = "Stop scanning";
                DiscoveryHint.Text = "Looking for nearby Samsung Galaxy watches and bands…";
            }
            else if (_devices.Count > 0)
            {
                ScanButton.Content = "Find devices";
                DiscoveryHint.Text = $"Found {_devices.Count} likely Samsung wearable(s). Scanning stopped automatically. Click a device to connect.";
            }
            else
            {
                ScanButton.Content = "Find devices";
                DiscoveryHint.Text = "Bluetooth scanning could not be started.";
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ScanButton.Content = "Find devices";
                DiscoveryHint.Text = $"Could not start Bluetooth scanning: {ex.Message}";
            }
            System.Diagnostics.Debug.WriteLine($"Bluetooth scan start error: {ex}");
        }
        finally
        {
            if (!_isClosed)
                ScanButton.IsEnabled = true;
        }
    }


    private static SavedWearableConnection? LoadSavedWearableConnection()
    {
        try
        {
            if (!File.Exists(SavedConnectionPath))
                return null;
            return JsonSerializer.Deserialize<SavedWearableConnection>(File.ReadAllText(SavedConnectionPath));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read saved wearable connection: {ex}");
            return null;
        }
    }

    private static void SaveWearableConnection(string address, string? deviceInformationId, string name)
    {
        try
        {
            var directory = Path.GetDirectoryName(SavedConnectionPath)!;
            Directory.CreateDirectory(directory);
            var saved = new SavedWearableConnection(address, deviceInformationId, name);
            File.WriteAllText(SavedConnectionPath, JsonSerializer.Serialize(saved));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save wearable connection: {ex}");
        }
    }

    private async Task TryReconnectSavedWearableAsync()
    {
        var saved = LoadSavedWearableConnection();
        if (saved is null || _isClosed || _connectingDeviceId is not null)
            return;

        _connectingDeviceId = saved.Address;
        DiscoveryHint.Text = $"Reconnecting to your saved {saved.Name} using its existing Windows Bluetooth bond…";
        try
        {
            var report = await _connection.ConnectAndInspectAsync(saved.Address, saved.DeviceInformationId);
            _connectedDeviceId = _connection.ConnectedBluetoothAddress ?? saved.Address;
            _connectionLostDeviceId = null;
            DiscoveryHint.Text = $"Reconnected to {saved.Name}. Windows reused the PC's saved Bluetooth bond. {report}";
        }
        catch (Exception ex)
        {
            _connectedDeviceId = null;
            _connectionLostDeviceId = saved.Address;
            DiscoveryHint.Text = $"Your saved {saved.Name} is not currently reachable. Turn on Bluetooth, bring it nearby, and choose Find devices to retry. No new pairing or reset was attempted. Details: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"Saved wearable reconnect failed: {ex}");
        }
        finally
        {
            _connectingDeviceId = null;
        }
    }

    private async void PairThisPc_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Microsoft.UI.Xaml.Controls.Button button
            || button.Tag is not WearableDevice selected)
            return;

        if (_connectingDeviceId is not null || !_pairingDeviceIds.Add(selected.Id))
        {
            DiscoveryHint.Text = "Finish the current Bluetooth operation before starting another pairing.";
            return;
        }

        button.IsEnabled = false;
        try
        {
            // This is a second, independent Windows bond. It does not copy or
            // replace the phone's LTK/IRK. The Fit3 firmware has five BLE peer
            // slots; when all are occupied, adding another can evict the oldest.

            DeviceInformation? deviceInfo = null;
            if (!string.IsNullOrWhiteSpace(selected.DeviceInformationId))
                deviceInfo = await DeviceInformation.CreateFromIdAsync(selected.DeviceInformationId);

            // Advertisement-only entries may not yet have a Windows device ID.
            // Resolve the current address through the Windows BLE API in that case.
            if (deviceInfo is null
                && ulong.TryParse(selected.Id, System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var address))
            {
                using var bleDevice = await global::Windows.Devices.Bluetooth.BluetoothLEDevice
                    .FromBluetoothAddressAsync(address);
                deviceInfo = bleDevice?.DeviceInformation;
            }

            if (deviceInfo is null)
            {
                DiscoveryHint.Text = "Windows could not resolve a pairable device identity. Scan again and retry.";
                return;
            }

            if (!deviceInfo.Pairing.IsPaired)
            {
                if (!deviceInfo.Pairing.CanPair)
                {
                    DiscoveryHint.Text = "Windows currently reports that this wearable cannot be paired. No reset or unpair was attempted.";
                    return;
                }

                DiscoveryHint.Text = $"Starting a separate Windows Bluetooth pairing with {selected.Name}…";
                var result = await deviceInfo.Pairing.PairAsync(
                    DevicePairingProtectionLevel.EncryptionAndAuthentication);

                if (result.Status is not DevicePairingResultStatus.Paired
                    and not DevicePairingResultStatus.AlreadyPaired)
                {
                    DiscoveryHint.Text = $"Windows pairing was not completed ({result.Status}). The app did not reset or unpair the wearable.";
                    return;
                }
            }

            DiscoveryHint.Text = $"Windows has a Bluetooth bond for {selected.Name}. Connecting over GATT…";
            var protocolReport = await _connection.ConnectAndInspectAsync(selected.Id, deviceInfo.Id);
            _connectedDeviceId = _connection.ConnectedBluetoothAddress ?? selected.Id;
            _connectionLostDeviceId = null;
            SaveWearableConnection(_connectedDeviceId, deviceInfo.Id, selected.Name);
            DiscoveryHint.Text = $"Windows Bluetooth pairing completed and the Fit3 SAP session was attempted for {selected.Name}. The PC's bond is saved for automatic reconnect when this app next opens. {protocolReport}";
        }
        catch (Exception ex)
        {
            DiscoveryHint.Text = $"Could not pair/connect to {selected.Name}: {ex.Message}. No factory reset or unpair was requested.";
            System.Diagnostics.Debug.WriteLine($"Windows BLE pairing error: {ex}");
        }
        finally
        {
            _pairingDeviceIds.Remove(selected.Id);
            button.IsEnabled = true;
        }
    }

    private async void DevicesList_ItemClick(object sender, Microsoft.UI.Xaml.Controls.ItemClickEventArgs e)
    {
        if (e.ClickedItem is not WearableDevice selected)
            return;

        if (_connectedDeviceId == selected.Id && _connection.IsConnected)
        {
            DiscoveryHint.Text = $"{selected.Name} is connected.";
            return;
        }

        if (_connectingDeviceId is not null)
        {
            if (!string.Equals(_connectingDeviceId, selected.Id, StringComparison.OrdinalIgnoreCase))
            {
                // The connection service owns one GATT session. Revert the UI
                // selection instead of starting a second session concurrently.
                _isRefreshingDevices = true;
                try
                {
                    DevicesList.SelectedItem = _devices.GetValueOrDefault(_connectingDeviceId);
                }
                finally
                {
                    _isRefreshingDevices = false;
                }

                var activeName = _devices.GetValueOrDefault(_connectingDeviceId)?.Name ?? "the selected wearable";
                DiscoveryHint.Text = $"Connecting to {activeName}. Wait for this attempt to finish before selecting another device.";
            }
            return;
        }

        _connectingDeviceId = selected.Id;
        _connectionLostDeviceId = null;
        DiscoveryHint.Text = $"Checking {selected.Name} without changing its pairing state…";

        try
        {
            // Open the existing BLE identity/address only. A failed connection
            // must never trigger pairing: the watch may still belong to another phone.
            var protocolReport = await _connection.ConnectAndInspectAsync(selected.Id, selected.DeviceInformationId);
            _connectedDeviceId = _connection.ConnectedBluetoothAddress ?? selected.Id;
            _connectionLostDeviceId = null;
            SaveWearableConnection(_connectedDeviceId, selected.DeviceInformationId, selected.Name);

            DiscoveryHint.Text = $"Connected to {selected.Name} over BLE. This Windows device identity is saved for reconnect on the next app launch. {protocolReport}";
        }
        catch (Exception ex)
        {
            _connectedDeviceId = null;
            _connectionLostDeviceId = selected.Id;
            DiscoveryHint.Text = $"Couldn't connect to {selected.Name}. No pairing or reset was attempted, so its existing phone setup remains untouched. Click it to retry. Details: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"BLE connection error: {ex}");
        }
        finally
        {
            _connectingDeviceId = null;
        }
    }


    private void Connection_ConnectionStateChanged(string address, bool connected)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed)
                return;

            // Ignore delayed events from a previously selected wearable.
            if (!string.Equals(_connectedDeviceId, address, StringComparison.OrdinalIgnoreCase))
                return;

            if (!connected)
            {
                // Disconnect events from an intentional session replacement can
                // arrive after a new session to the same address has connected.
                if (_connection.IsConnected
                    && string.Equals(_connection.ConnectedBluetoothAddress, address, StringComparison.OrdinalIgnoreCase))
                    return;

                _connectedDeviceId = null;
                _connectionLostDeviceId = address;
                _isRefreshingDevices = true;
                try { DevicesList.SelectedItem = null; }
                finally { _isRefreshingDevices = false; }
                var name = _devices.GetValueOrDefault(address)?.Name ?? "your wearable";
                DiscoveryHint.Text = $"Connection to {name} was lost. Click it to reconnect.";
            }
        });
    }

    private void Discovery_DevicesChanged(object? sender, IReadOnlyList<WearableDevice> devices)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed)
                return;

            // Reconcile against the service snapshot so expired BLE advertisements
            // disappear from the UI instead of remaining indefinitely.
            _devices.Clear();
            foreach (var device in devices)
                _devices[device.Id] = device;

            var selectedId = (DevicesList.SelectedItem as WearableDevice)?.Id;
            var items = _devices.Values.OrderByDescending(device => device.LastSeen).ToArray();

            _isRefreshingDevices = true;
            try
            {
                DevicesList.ItemsSource = items;
                if (selectedId is not null)
                    DevicesList.SelectedItem = items.FirstOrDefault(device => device.Id == selectedId);
            }
            finally
            {
                _isRefreshingDevices = false;
            }

            if (_devices.Count > 0 && _discovery.IsScanning)
            {
                _discovery.Stop();
                ScanButton.Content = "Find devices";
            }

            DiscoveryHint.Text = _connectedDeviceId is not null
                ? $"Connected to {_devices.GetValueOrDefault(_connectedDeviceId)?.Name ?? "your wearable"}."
                : _connectingDeviceId is not null
                    ? $"Connecting to {_devices.GetValueOrDefault(_connectingDeviceId)?.Name ?? "your wearable"}…"
                    : _connectionLostDeviceId is not null
                            ? $"Connection to {_devices.GetValueOrDefault(_connectionLostDeviceId)?.Name ?? "your saved wearable"} isn't active. Select it to try again."
                            : _devices.Count == 0
                                ? "Choose Find devices to look for nearby Samsung wearables."
                                : $"Found {_devices.Count} likely Samsung wearable(s). Click a device to connect.";
        });
    }
}
