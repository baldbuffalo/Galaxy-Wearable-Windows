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
using global::Windows.Devices.Bluetooth;
using global::Windows.Devices.Enumeration;
using System.Runtime.InteropServices;

namespace GalaxyWearable.Windows;

public sealed partial class MainWindow : Window
{
    private readonly BluetoothDiscoveryService _discovery = new();
    private readonly BluetoothConnectionService _connection = new();
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Task _startupDeviceCleanupTask;
    private SavedWearableConnection? _completedSavedConnection;
    private readonly Dictionary<string, WearableDevice> _devices = new();
    private readonly HashSet<string> _pairingDeviceIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _isRefreshingDevices;
    private string? _connectingDeviceId;
    private string? _connectedDeviceId;
    private string? _connectionLostDeviceId;
    private bool _isClosed;

    private sealed record SavedWearableConnection(string Address, string? DeviceInformationId, string Name, bool SetupCompleted);

    private static string SavedConnectionPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GalaxyWearable", "saved-wearable.json");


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

        // Remove legacy/incomplete app state and stale Windows BLE bonds before setup can reuse them.
        _startupDeviceCleanupTask = ClearPendingWearableStateAsync();
    }



    private async Task<bool> ConfirmFit3UserAgreementAsync()
    {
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
                // Keep agreement acceptance in memory only until the band confirms all setup stages.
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


    private async Task ClearPendingWearableStateAsync()
    {
        try
        {
            var agreementPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GalaxyWearable", "fit3-oobe-agreement-accepted.txt");
            if (File.Exists(agreementPath))
                File.Delete(agreementPath);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not clear legacy Fit3 agreement marker: {ex}");
        }

        // Only retain a saved record written by a build that required the band's
        // final OOBE acknowledgement. Older records may represent a half-finished setup.
        try
        {
            if (File.Exists(SavedConnectionPath))
            {
                SavedWearableConnection? saved = null;
                try
                {
                    var json = await File.ReadAllTextAsync(SavedConnectionPath);
                    saved = JsonSerializer.Deserialize<SavedWearableConnection>(json);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Could not read saved wearable state; treating it as incomplete: {ex}");
                }

                if (saved is { SetupCompleted: true }
                    && !string.IsNullOrWhiteSpace(saved.Address)
                    && !string.IsNullOrWhiteSpace(saved.Name))
                {
                    _completedSavedConnection = saved;
                }
                else
                {
                    File.Delete(SavedConnectionPath);
                    _completedSavedConnection = null;
                    System.Diagnostics.Debug.WriteLine("Removed legacy or incomplete saved wearable state.");
                }
            }
        }
        catch (Exception ex)
        {
            _completedSavedConnection = null;
            System.Diagnostics.Debug.WriteLine($"Could not clear incomplete saved wearable state: {ex}");
        }

        // Windows keeps its BLE bond separately from this app's JSON file.
        // Remove Fit3 bonds that have no app record proving full first-run setup.
        try
        {
            var selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            var pairedDevices = await DeviceInformation.FindAllAsync(selector);
            foreach (var info in pairedDevices)
            {
                if (!IsGalaxyFit3Name(info.Name) || IsSavedSetupFor(info))
                    continue;

                try
                {
                    var result = await info.Pairing.UnpairAsync();
                    if (result.Status is DeviceUnpairingResultStatus.Unpaired
                        or DeviceUnpairingResultStatus.AlreadyUnpaired)
                    {
                        System.Diagnostics.Debug.WriteLine($"Removed incomplete Windows Bluetooth bond for {info.Name}.");
                    }
                    else
                    {
                        System.Diagnostics.Debug.WriteLine($"Windows could not remove the incomplete Fit3 bond for {info.Name}: {result.Status}.");
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Could not remove incomplete Windows Fit3 bond for {info.Name}: {ex}");
                }
            }
        }
        catch (Exception ex)
        {
            // PairThisPc_Click repeats this check for the selected device before GATT access.
            System.Diagnostics.Debug.WriteLine($"Could not enumerate paired Windows Fit3 devices during startup cleanup: {ex}");
        }
    }

    private static bool IsGalaxyFit3Name(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (name.Contains("Galaxy Fit3", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Galaxy Fit 3", StringComparison.OrdinalIgnoreCase));

    private bool IsSavedSetupFor(DeviceInformation deviceInfo) =>
        _completedSavedConnection is { SetupCompleted: true } saved
        && (string.Equals(saved.DeviceInformationId, deviceInfo.Id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(saved.Name, deviceInfo.Name, StringComparison.OrdinalIgnoreCase));



    private bool SaveWearableConnection(string address, string? deviceInformationId, string name)
    {
        try
        {
            var directory = Path.GetDirectoryName(SavedConnectionPath)!;
            Directory.CreateDirectory(directory);
            var saved = new SavedWearableConnection(address, deviceInformationId, name, SetupCompleted: true);
            File.WriteAllText(SavedConnectionPath, JsonSerializer.Serialize(saved));
            _completedSavedConnection = saved;
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save wearable connection: {ex}");
            return false;
        }
    }

    private static async Task RemoveWindowsPairingAsync(string deviceInformationId)
    {
        var current = await DeviceInformation.CreateFromIdAsync(deviceInformationId);
        if (current is null || !current.Pairing.IsPaired)
            return;

        var result = await current.Pairing.UnpairAsync();
        if (result.Status is not DeviceUnpairingResultStatus.Unpaired
            and not DeviceUnpairingResultStatus.AlreadyUnpaired)
        {
            throw new InvalidOperationException($"Windows could not remove the incomplete Bluetooth bond ({result.Status}).");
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
        DeviceInformation? deviceInfo = null;
        try
        {
            // Startup cleanup must finish before this setup path can use a Windows bond.
            await _startupDeviceCleanupTask;

            if (!string.IsNullOrWhiteSpace(selected.DeviceInformationId))
                deviceInfo = await DeviceInformation.CreateFromIdAsync(selected.DeviceInformationId);

            // Advertisement-only entries may not yet have a Windows device ID.
            if (deviceInfo is null
                && ulong.TryParse(selected.Id, System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var address))
            {
                using var bleDevice = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
                deviceInfo = bleDevice?.DeviceInformation;
            }

            if (deviceInfo is null)
            {
                DiscoveryHint.Text = "Windows could not resolve a pairable device identity. Scan again and retry.";
                return;
            }

            // A paired Fit3 with no verified full-setup record is stale. Remove that
            // Windows-side bond and create a fresh one instead of reusing it for GATT.
            if (deviceInfo.Pairing.IsPaired && !IsSavedSetupFor(deviceInfo))
            {
                DiscoveryHint.Text = $"Removing the old incomplete Windows Bluetooth bond for {selected.Name}…";
                var unpairResult = await deviceInfo.Pairing.UnpairAsync();
                if (unpairResult.Status is not DeviceUnpairingResultStatus.Unpaired
                    and not DeviceUnpairingResultStatus.AlreadyUnpaired)
                {
                    throw new InvalidOperationException($"Windows could not remove the old Bluetooth bond ({unpairResult.Status}).");
                }

                deviceInfo = await DeviceInformation.CreateFromIdAsync(deviceInfo.Id);
                if (deviceInfo is null)
                    throw new InvalidOperationException("Windows removed the old bond but could not refresh the device identity.");
            }

            if (!deviceInfo.Pairing.IsPaired)
            {
                if (!deviceInfo.Pairing.CanPair)
                {
                    DiscoveryHint.Text = "Windows currently reports that this wearable cannot be paired. No factory reset was attempted.";
                    return;
                }

                DiscoveryHint.Text = $"Starting a fresh Windows Bluetooth pairing with {selected.Name}…";
                var result = await deviceInfo.Pairing.PairAsync(
                    DevicePairingProtectionLevel.EncryptionAndAuthentication);

                if (result.Status is not DevicePairingResultStatus.Paired
                    and not DevicePairingResultStatus.AlreadyPaired)
                {
                    throw new InvalidOperationException($"Windows pairing was not completed ({result.Status}).");
                }
            }

            DiscoveryHint.Text = $"Fresh Windows Bluetooth pairing is ready for {selected.Name}. Connecting over GATT…";
            var protocolReport = await _connection.ConnectAndInspectAsync(selected.Id, deviceInfo.Id);
            _connectedDeviceId = _connection.ConnectedBluetoothAddress ?? selected.Id;
            _connectionLostDeviceId = null;

            if (protocolReport.Contains("Fit3 first-run OOBE sequence completed successfully", StringComparison.OrdinalIgnoreCase))
            {
                if (SaveWearableConnection(_connectedDeviceId, deviceInfo.Id, selected.Name))
                    DiscoveryHint.Text = $"Fit3 first-run setup was acknowledged by the band. The device is now saved for reconnect. {protocolReport}";
                else
                    DiscoveryHint.Text = $"Fit3 first-run setup was acknowledged by the band, but Windows/app connection details could not be saved. {protocolReport}";
            }
            else
            {
                await _connection.DisconnectAsync();
                _connectedDeviceId = null;
                _connectionLostDeviceId = selected.Id;

                if (!IsSavedSetupFor(deviceInfo))
                {
                    await RemoveWindowsPairingAsync(deviceInfo.Id);
                    DiscoveryHint.Text = $"Fit3 setup is NOT complete. The app did not save the device, and the incomplete Windows Bluetooth bond was removed. {protocolReport}";
                }
                else
                {
                    DiscoveryHint.Text = $"The existing completed Fit3 pairing was kept, but first-run setup was not repeated. The device was not changed. {protocolReport}";
                }
            }
        }
        catch (Exception ex)
        {
            try
            {
                await _connection.DisconnectAsync();
                _connectedDeviceId = null;
                if (deviceInfo is not null && !IsSavedSetupFor(deviceInfo))
                    await RemoveWindowsPairingAsync(deviceInfo.Id);
            }
            catch (Exception cleanupException)
            {
                System.Diagnostics.Debug.WriteLine($"Incomplete Fit3 pairing cleanup failed: {cleanupException}");
            }

            DiscoveryHint.Text = $"Could not complete setup for {selected.Name}: {ex.Message}. Any unverified Windows Bluetooth bond was cleared where Windows allowed it; the watch was not factory-reset.";
            System.Diagnostics.Debug.WriteLine($"Windows BLE setup error: {ex}");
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
            DiscoveryHint.Text = $"Connected to {selected.Name} over BLE as a temporary session. It will only be saved after full Fit3 setup is acknowledged. {protocolReport}";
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
