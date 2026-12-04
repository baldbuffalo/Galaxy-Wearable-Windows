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
    private readonly Dictionary<string, WearableDevice> _devices = new();
    private readonly HashSet<string> _pairingDeviceIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _isRefreshingDevices;
    private string? _connectingDeviceId;
    private string? _connectedDeviceId;
    private string? _connectionLostDeviceId;
    private bool _isClosed;
    private bool _hasCompletedFit3Setup;
    private SavedWearableConnection? _savedWearableConnection;
    private readonly HealthConnectBridgeClient _healthConnectBridge = new();
    private string _healthBridgeEndpoint = "http://127.0.0.1:18765";
    private bool _healthBridgeConnected;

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
        _healthBridgeEndpoint = ReadHealthBridgeEndpoint();
        HealthBridgeEndpointTextBox.Text = _healthBridgeEndpoint;
        _connection.ImportHealthStepsAsync = ImportFit3StepsToHealthConnectAsync;
        _connection.HealthSyncStatusChanged += Connection_HealthSyncStatusChanged;
        // Start every registered app image loading in the background.
        WearableImageCatalog.PreloadAll();
        _discovery.DevicesChanged += Discovery_DevicesChanged;
        _connection.ConnectionStateChanged += Connection_ConnectionStateChanged;
        Closed += async (_, _) =>
        {
            _isClosed = true;
            _discovery.DevicesChanged -= Discovery_DevicesChanged;
            _connection.ConnectionStateChanged -= Connection_ConnectionStateChanged;
            _connection.HealthSyncStatusChanged -= Connection_HealthSyncStatusChanged;
            _connection.ImportHealthStepsAsync = null;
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

        // Do not modify saved state at startup. Restore the home screen only when a
        // previously completed Fit3 setup still has a Windows Bluetooth bond.
        _dispatcherQueue.TryEnqueue(async () => await RestoreSavedWearableAsync());
    }

    private async Task RestoreSavedWearableAsync()
    {
        var saved = ReadSavedWearableConnection();
        if (saved is not { SetupCompleted: true }
            || string.IsNullOrWhiteSpace(saved.Address)
            || string.IsNullOrWhiteSpace(saved.Name))
            return;

        _savedWearableConnection = saved;
        DeviceInformation? deviceInfo = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(saved.DeviceInformationId))
                deviceInfo = await DeviceInformation.CreateFromIdAsync(saved.DeviceInformationId);

            if (deviceInfo is null || !deviceInfo.Pairing.IsPaired)
            {
                var pairedDevices = await DeviceInformation.FindAllAsync(
                    BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));
                deviceInfo = pairedDevices.FirstOrDefault(info =>
                    IsGalaxyFit3Name(info.Name)
                    && (string.Equals(info.Id, saved.DeviceInformationId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(info.Name, saved.Name, StringComparison.OrdinalIgnoreCase)));
            }

            if (deviceInfo is null || !deviceInfo.Pairing.IsPaired)
            {
                DiscoveryHint.Text = "A completed Fit3 setup record exists, but Windows does not currently report its Bluetooth pairing. Choose Find devices to check nearby wearables.";
                return;
            }

            _hasCompletedFit3Setup = true;
            ShowHomePage(saved.Name);
            await ConnectSavedWearableAsync(saved, deviceInfo);
        }
        catch (Exception ex)
        {
            // Keep the completed record and Windows bond. A failed reconnect is not
            // evidence that setup was incomplete, and startup must remain non-destructive.
            _hasCompletedFit3Setup = true;
            ShowHomePage(saved.Name);
            HomeConnectionStatus.Text = "Paired · Not connected";
            HomeConnectionIndicator.Fill = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
            HomeStatusDetail.Text = $"Windows still has the saved setup, but the live connection failed: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"Saved Fit3 reconnect failed: {ex}");
        }
    }

    private async Task ConnectSavedWearableAsync(SavedWearableConnection saved, DeviceInformation deviceInfo)
    {
        if (_connectingDeviceId is not null)
            return;

        _connectingDeviceId = saved.Address;
        HomeConnectionStatus.Text = "Connecting…";
        HomeConnectionIndicator.Fill = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
        HomeStatusDetail.Text = "Opening the saved Windows Bluetooth pairing and starting the Fit3 companion session.";
        ReconnectButton.IsEnabled = false;

        try
        {
            var protocolReport = await _connection.ConnectAndInspectAsync(saved.Address, deviceInfo.Id);
            _connectedDeviceId = _connection.ConnectedBluetoothAddress ?? saved.Address;
            _connectionLostDeviceId = null;

            if (_connection.IsConnected)
            {
                HomeConnectionStatus.Text = "Connected";
                HomeConnectionIndicator.Fill = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
                HomeStatusDetail.Text = protocolReport.Contains(
                    "Fit3 first-run OOBE sequence completed successfully", StringComparison.OrdinalIgnoreCase)
                    ? "The Fit3 companion session is active and the band confirmed its setup sequence."
                    : "The Windows Bluetooth link is active. Some companion services may not be responding yet.";
            }
            else
            {
                HomeConnectionStatus.Text = "Paired · Not connected";
                HomeConnectionIndicator.Fill = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
                HomeStatusDetail.Text = "Windows still has the completed pairing, but the Fit3 did not establish an active BLE connection. Select Reconnect to try again.";
            }
        }
        catch (Exception ex)
        {
            _connectedDeviceId = null;
            _connectionLostDeviceId = saved.Address;
            HomeConnectionStatus.Text = "Paired · Not connected";
            HomeConnectionIndicator.Fill = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
            HomeStatusDetail.Text = $"The saved Windows pairing is still available, but connection failed: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"Fit3 reconnect attempt failed: {ex}");
        }
        finally
        {
            _connectingDeviceId = null;
            ReconnectButton.IsEnabled = true;
        }
    }

    private void ShowHomePage(string deviceName)
    {
        HomeDeviceName.Text = deviceName;
        HomeDeviceImage.Source = WearableImageCatalog.GetForDevice(deviceName);
        MainPage.Visibility = Visibility.Collapsed;
        UpdatesPage.Visibility = Visibility.Collapsed;
        HomePage.Visibility = Visibility.Visible;
    }

    private void BackToDevices_Click(object sender, RoutedEventArgs e)
    {
        HomePage.Visibility = Visibility.Collapsed;
        UpdatesPage.Visibility = Visibility.Collapsed;
        MainPage.Visibility = Visibility.Visible;
    }

    private async void ReconnectSavedDevice_Click(object sender, RoutedEventArgs e)
    {
        var saved = _savedWearableConnection ?? ReadSavedWearableConnection();
        if (saved is not { SetupCompleted: true })
        {
            HomeConnectionStatus.Text = "Setup record not found";
            HomeStatusDetail.Text = "Set up the Fit3 on this PC again from My devices.";
            return;
        }

        try
        {
            DeviceInformation? deviceInfo = null;
            if (!string.IsNullOrWhiteSpace(saved.DeviceInformationId))
                deviceInfo = await DeviceInformation.CreateFromIdAsync(saved.DeviceInformationId);

            if (deviceInfo is null || !deviceInfo.Pairing.IsPaired)
            {
                var pairedDevices = await DeviceInformation.FindAllAsync(
                    BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));
                deviceInfo = pairedDevices.FirstOrDefault(info =>
                    IsGalaxyFit3Name(info.Name)
                    && (string.Equals(info.Id, saved.DeviceInformationId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(info.Name, saved.Name, StringComparison.OrdinalIgnoreCase)));
            }

            if (deviceInfo is null || !deviceInfo.Pairing.IsPaired)
            {
                HomeConnectionStatus.Text = "Not paired in Windows";
                HomeStatusDetail.Text = "Windows no longer reports the saved Fit3 Bluetooth pairing. Use My devices to set it up again.";
                return;
            }

            _hasCompletedFit3Setup = true;
            await ConnectSavedWearableAsync(saved, deviceInfo);
        }
        catch (Exception ex)
        {
            HomeConnectionStatus.Text = "Reconnect failed";
            HomeStatusDetail.Text = ex.Message;
        }
    }

    private static string HealthBridgeEndpointPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GalaxyWearable", "health-bridge-endpoint.txt");

    private static string ReadHealthBridgeEndpoint()
    {
        try
        {
            var path = HealthBridgeEndpointPath;
            if (File.Exists(path))
            {
                var saved = File.ReadAllText(path).Trim();
                if (Uri.TryCreate(saved, UriKind.Absolute, out var uri)
                    && uri.Scheme is "http" or "https")
                    return saved;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read Health Bridge endpoint: {ex}");
        }

        return "http://127.0.0.1:18765";
    }

    private void SaveHealthBridgeEndpoint(string endpoint)
    {
        try
        {
            var path = HealthBridgeEndpointPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, endpoint);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save Health Bridge endpoint: {ex}");
        }
    }

    private async void TestHealthBridge_Click(object sender, RoutedEventArgs e)
    {
        await TestHealthBridgeConnectionAsync();
    }

    private async Task<bool> TestHealthBridgeConnectionAsync()
    {
        var endpoint = HealthBridgeEndpointTextBox.Text.Trim();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            _healthBridgeConnected = false;
            UpdateHealthSyncStatus("Enter a valid Android bridge URL, for example http://127.0.0.1:18765.");
            return false;
        }

        _healthBridgeEndpoint = endpoint.TrimEnd('/');
        SaveHealthBridgeEndpoint(_healthBridgeEndpoint);
        TestHealthBridgeButton.IsEnabled = false;
        try
        {
            var status = await _healthConnectBridge.GetStatusAsync(_healthBridgeEndpoint);
            _healthBridgeConnected = status.Ok && status.HealthConnectAvailable && status.StepsWriteGranted;
            if (!status.HealthConnectAvailable)
            {
                UpdateHealthSyncStatus("Android bridge found, but Health Connect is unavailable. Install or enable the Health Connect provider in the Android environment.");
                return false;
            }

            if (!status.StepsWriteGranted)
            {
                UpdateHealthSyncStatus("Android bridge found, but Steps write permission has not been granted. Open the Health Bridge APK and grant permission.");
                return false;
            }

            UpdateHealthSyncStatus("Android Health Connect bridge connected. Steps write permission is ready. Enable Samsung Health read access to Steps under Settings → Health Connect.");
            return true;
        }
        catch (Exception ex)
        {
            _healthBridgeConnected = false;
            UpdateHealthSyncStatus($"Could not reach the Android Health Bridge at {_healthBridgeEndpoint}: {ex.Message}. Start the APK bridge and run adb forward tcp:18765 tcp:18765.");
            return false;
        }
        finally
        {
            TestHealthBridgeButton.IsEnabled = true;
        }
    }

    private async void SyncHealthNow_Click(object sender, RoutedEventArgs e)
    {
        if (!await TestHealthBridgeConnectionAsync())
            return;

        SyncHealthNowButton.IsEnabled = false;
        try
        {
            await _connection.RequestHealthSyncAsync();
        }
        finally
        {
            SyncHealthNowButton.IsEnabled = true;
        }
    }

    private async Task<bool> ImportFit3StepsToHealthConnectAsync(
        IReadOnlyList<Fit3HealthProtocol.StepInterval> intervals)
    {
        if (intervals.Count == 0)
            return true;

        try
        {
            var result = await _healthConnectBridge.ImportStepsAsync(
                _healthBridgeEndpoint,
                _connection.ConnectedBluetoothAddress ?? "Fit3",
                intervals);

            var successful = result.Ok && result.AcceptedRecords == intervals.Count;
            if (successful)
            {
                _healthBridgeConnected = true;
                UpdateHealthSyncStatus($"Health Connect accepted {result.AcceptedRecords} Fit3 step intervals. Samsung Health can import them once its Steps read permission is enabled.");
                return true;
            }

            UpdateHealthSyncStatus(result.Error
                ?? $"Health Connect accepted {result.AcceptedRecords} of {intervals.Count} step intervals. The Fit3 batch was not acknowledged.");
            return false;
        }
        catch (Exception ex)
        {
            _healthBridgeConnected = false;
            UpdateHealthSyncStatus($"Health Connect import failed: {ex.Message}. The Fit3 batch was not acknowledged and can be retried.");
            return false;
        }
    }

    private void Connection_HealthSyncStatusChanged(string status)
    {
        UpdateHealthSyncStatus(status);
    }

    private void UpdateHealthSyncStatus(string status)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed)
                return;

            HealthSyncStatusText.Text = status.StartsWith("Saved ", StringComparison.OrdinalIgnoreCase)
                || status.StartsWith("Health Connect accepted", StringComparison.OrdinalIgnoreCase)
                ? "Fit3 data saved to Health Connect"
                : _healthBridgeConnected ? "Health Connect bridge connected" : "Health sync status";
            HealthSyncDetailText.Text = status;
        });
    }

    private async Task<bool> ConfirmFit3UserAgreementAsync()
    {
        // A completed setup record means the user already accepted the band agreement.
        // Reconnects should repeat the protocol acknowledgement without prompting again.
        if (_hasCompletedFit3Setup)
            return true;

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


    private static string AgreementMarkerPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GalaxyWearable", "fit3-oobe-agreement-accepted.txt");

    private static bool IsGalaxyFit3Name(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (name.Contains("Galaxy Fit3", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Galaxy Fit 3", StringComparison.OrdinalIgnoreCase));

    private static SavedWearableConnection? ReadSavedWearableConnection()
    {
        if (!File.Exists(SavedConnectionPath))
            return null;

        try
        {
            return JsonSerializer.Deserialize<SavedWearableConnection>(
                File.ReadAllText(SavedConnectionPath));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read saved wearable data; it will be treated as stale: {ex}");
            return null;
        }
    }

    private static void RemoveSavedWearableFiles()
    {
        if (File.Exists(SavedConnectionPath))
            File.Delete(SavedConnectionPath);

        if (File.Exists(AgreementMarkerPath))
            File.Delete(AgreementMarkerPath);
    }

    private static async Task RemoveWindowsPairingAsync(string? deviceInformationId)
    {
        if (string.IsNullOrWhiteSpace(deviceInformationId))
            return;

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

    private bool SaveWearableConnection(string address, string? deviceInformationId, string name)
    {
        try
        {
            var directory = Path.GetDirectoryName(SavedConnectionPath)!;
            Directory.CreateDirectory(directory);
            var saved = new SavedWearableConnection(address, deviceInformationId, name, SetupCompleted: true);
            File.WriteAllText(SavedConnectionPath, JsonSerializer.Serialize(saved));
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save wearable connection: {ex}");
            return false;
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
        _connectingDeviceId = selected.Id;
        _connectionLostDeviceId = null;
        DiscoveryHint.Text = $"Connecting to {selected.Name}…";

        DeviceInformation? deviceInfo = null;
        SavedWearableConnection? previousSavedInfo = null;
        var setupCompleted = false;

        try
        {
            // Yield once so the user sees "Connecting…" before background checks begin.
            await Task.Yield();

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
                throw new InvalidOperationException("Windows could not resolve a pairable device identity. Scan again and retry.");

            // Check saved state only after the user explicitly clicks setup.
            // This covers the app JSON, the legacy agreement marker, and Windows' own paired Fit3 list.
            previousSavedInfo = ReadSavedWearableConnection();
            var savedFileExists = File.Exists(SavedConnectionPath);
            var agreementMarkerExists = File.Exists(AgreementMarkerPath);

            var pairedFit3Devices = await DeviceInformation.FindAllAsync(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));
            var pairedFit3 = pairedFit3Devices
                .Where(info => IsGalaxyFit3Name(info.Name))
                .ToArray();
            var isFit3Setup = IsGalaxyFit3Name(selected.Name)
                || IsGalaxyFit3Name(previousSavedInfo?.Name);

            var hasWindowsFit3Bond = isFit3Setup
                && (deviceInfo.Pairing.IsPaired || pairedFit3.Length > 0);
            var hasSavedInfo = savedFileExists || agreementMarkerExists || hasWindowsFit3Bond;

            if (hasSavedInfo)
            {
                // Remove app-side state first, then remove any old Windows bond(s).
                // No stale key/bond is reused for this fresh setup attempt.
                RemoveSavedWearableFiles();

                var staleDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(previousSavedInfo?.DeviceInformationId))
                    staleDeviceIds.Add(previousSavedInfo.DeviceInformationId);
                if (!string.IsNullOrWhiteSpace(deviceInfo.Id) && deviceInfo.Pairing.IsPaired)
                    staleDeviceIds.Add(deviceInfo.Id);
                if (isFit3Setup)
                {
                    foreach (var paired in pairedFit3)
                        staleDeviceIds.Add(paired.Id);
                }

                foreach (var staleId in staleDeviceIds)
                    await RemoveWindowsPairingAsync(staleId);

                // Recreate DeviceInformation after unpairing before PairAsync.
                deviceInfo = await DeviceInformation.CreateFromIdAsync(deviceInfo.Id);
                if (deviceInfo is null)
                    throw new InvalidOperationException("The old Bluetooth bond was removed, but Windows could not refresh the device identity.");
            }

            if (!deviceInfo.Pairing.IsPaired)
            {
                if (!deviceInfo.Pairing.CanPair)
                    throw new InvalidOperationException("Windows currently reports that this wearable cannot be paired.");

                var result = await deviceInfo.Pairing.PairAsync(
                    DevicePairingProtectionLevel.EncryptionAndAuthentication);

                if (result.Status is not DevicePairingResultStatus.Paired
                    and not DevicePairingResultStatus.AlreadyPaired)
                {
                    throw new InvalidOperationException($"Fresh Windows Bluetooth pairing was not completed ({result.Status}).");
                }
            }

            DiscoveryHint.Text = $"Connecting to {selected.Name}…";
            var protocolReport = await _connection.ConnectAndInspectAsync(selected.Id, deviceInfo.Id);
            _connectedDeviceId = _connection.ConnectedBluetoothAddress ?? selected.Id;

            if (protocolReport.Contains("Fit3 first-run OOBE sequence completed successfully", StringComparison.OrdinalIgnoreCase))
            {
                setupCompleted = true;
                _hasCompletedFit3Setup = true;
                _savedWearableConnection = new SavedWearableConnection(
                    _connectedDeviceId, deviceInfo.Id, selected.Name, SetupCompleted: true);
                if (!SaveWearableConnection(_connectedDeviceId, deviceInfo.Id, selected.Name))
                {
                    DiscoveryHint.Text = $"Fit3 setup completed successfully, but the app could not save its connection record. The Windows Bluetooth pairing was kept. {protocolReport}";
                }
                else
                {
                    DiscoveryHint.Text = $"Fit3 setup completed successfully. The device is now saved for reconnect. {protocolReport}";
                }

                ShowHomePage(selected.Name);
                HomeConnectionStatus.Text = _connection.IsConnected ? "Connected" : "Setup complete";
                HomeConnectionIndicator.Fill = (Brush)Application.Current.Resources[
                    _connection.IsConnected ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush"];
                HomeStatusDetail.Text = _connection.IsConnected
                    ? "The Fit3 has completed first-run setup and is connected to this PC."
                    : "The Fit3 completed first-run setup. Select Reconnect to open a new session.";
            }
            else
            {
                await _connection.DisconnectAsync();
                _connectedDeviceId = null;
                _connectionLostDeviceId = selected.Id;

                // A failed or incomplete setup must leave neither app-side saved data
                // nor a Windows pairing that could be mistaken for a completed setup.
                RemoveSavedWearableFiles();
                await RemoveWindowsPairingAsync(deviceInfo.Id);
                DiscoveryHint.Text = $"Fit3 setup is NOT complete. Saved data and the incomplete Windows Bluetooth bond were removed. {protocolReport}";
            }
        }
        catch (Exception ex)
        {
            if (!setupCompleted)
            {
                try
                {
                    await _connection.DisconnectAsync();
                    _connectedDeviceId = null;
                }
                catch (Exception disconnectException)
                {
                    System.Diagnostics.Debug.WriteLine($"Fit3 setup disconnect cleanup failed: {disconnectException}");
                }

                try
                {
                    RemoveSavedWearableFiles();
                }
                catch (Exception fileCleanupException)
                {
                    System.Diagnostics.Debug.WriteLine($"Fit3 saved-file cleanup failed: {fileCleanupException}");
                }

                try
                {
                    if (deviceInfo is not null)
                        await RemoveWindowsPairingAsync(deviceInfo.Id);

                    if (!string.IsNullOrWhiteSpace(previousSavedInfo?.DeviceInformationId)
                        && !string.Equals(previousSavedInfo.DeviceInformationId, deviceInfo?.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        await RemoveWindowsPairingAsync(previousSavedInfo.DeviceInformationId);
                    }
                }
                catch (Exception pairingCleanupException)
                {
                    System.Diagnostics.Debug.WriteLine($"Incomplete Windows Fit3 pairing cleanup failed: {pairingCleanupException}");
                }
            }

            _connectionLostDeviceId = selected.Id;
            DiscoveryHint.Text = $"Could not complete setup for {selected.Name}: {ex.Message}. Any incomplete saved data and Windows pairing were cleared where Windows allowed it; the watch was not factory-reset.";
            System.Diagnostics.Debug.WriteLine($"Windows BLE setup error: {ex}");
        }
        finally
        {
            _connectingDeviceId = null;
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
                if (HomePage.Visibility == Visibility.Visible)
                {
                    HomeConnectionStatus.Text = "Paired · Disconnected";
                    HomeConnectionIndicator.Fill = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
                    HomeStatusDetail.Text = "The Fit3 Bluetooth connection was lost. The saved pairing is still available; select Reconnect to try again.";
                }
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
