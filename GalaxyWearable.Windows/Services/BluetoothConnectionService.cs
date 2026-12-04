using System.Buffers.Binary;
using System.Globalization;
using global::Windows.Devices.Bluetooth;
using global::Windows.Devices.Bluetooth.GenericAttributeProfile;
using global::Windows.Storage.Streams;

namespace GalaxyWearable.Windows.Services;

/// <summary>
/// Opens a BLE GATT connection and inspects services without pretending that
/// a GATT connection completes Samsung's proprietary companion pairing flow.
/// </summary>
public sealed class BluetoothConnectionService : IDisposable, IAsyncDisposable
{
    private enum OobeStage
    {
        Idle,
        AwaitingCapability,
        WaitingForWatchInfo,
        WaitingForDeviceStatus,
        WaitingForInitialSettings,
        WaitingForUserAgreement,
        Complete,
        StoppedByUser
    }

    /// <summary>Called before sending the Fit3 user-agreement acknowledgement.</summary>
    public Func<Task<bool>>? ConfirmOobeUserAgreementAsync { get; set; }
    private BluetoothLEDevice? _device;
    private GattSession? _gattSession;
    private string? _gattSessionSetupNote;
    private readonly List<GattDeviceService> _services = new();
    private GattCharacteristic? _sapNotifyCharacteristic;
    private GattCharacteristic? _sapWriteCharacteristic;
    private TaskCompletionSource<bool>? _sapHandshakeCompleted;
    private TaskCompletionSource<bool>? _sapResponseReceived;
    private readonly SemaphoreSlim _sapWriteLock = new(1, 1);
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private readonly List<string> _sapDiagnostics = new();
    private int _sapTransportMtu;
    private int _sapHandshakeStarted;
    private volatile bool _sapNotificationCapabilityReceived;
    private CancellationTokenSource? _sapSessionCancellation;
    private bool _sapWatchInfoRequestSent;
    private OobeStage _sapOobeStage = OobeStage.Idle;
    private readonly SemaphoreSlim _healthMessageLock = new(1, 1);
    private readonly MemoryStream _healthChunkBuffer = new();
    private int _healthNextChunk;
    private int _healthSequence = 10000;
    public Func<IReadOnlyList<Fit3HealthProtocol.StepInterval>, Task<bool>>? ImportHealthStepsAsync { get; set; }
    public event Action<string>? HealthSyncStatusChanged;
    private volatile bool _sapWatchInfoResponseReceived;
    private volatile bool _sapDeviceStatusRequestSent;
    private int _disposed;

    private static readonly Guid SapServiceUuid = Guid.Parse("00001a1a-0000-1000-8000-00805f9b34fb");
    private static readonly Guid SapNotifyUuid = Guid.Parse("797ae4e9-2e58-4fe8-b48d-b5c79599fb9b");
    private static readonly Guid SapWriteUuid = Guid.Parse("63e30bad-4206-4596-839f-e47cbf7a4b5d");
    public event Action<string, bool>? ConnectionStateChanged;

    public bool IsConnected => _device?.ConnectionStatus == BluetoothConnectionStatus.Connected;
    public string? ConnectedBluetoothAddress => _device?.BluetoothAddress.ToString("X12");

    public async Task<string> ConnectAndInspectAsync(string bluetoothAddress, string? deviceInformationId = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _sessionLock.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return await ConnectAndInspectCoreAsync(bluetoothAddress, deviceInformationId);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task<string> ConnectAndInspectCoreAsync(string bluetoothAddress, string? deviceInformationId)
    {
        var hasAddress = ulong.TryParse(
            bluetoothAddress, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address);
        if (!hasAddress && string.IsNullOrWhiteSpace(deviceInformationId))
            throw new ArgumentException("The selected device has neither a valid Bluetooth address nor a Windows device ID.", nameof(bluetoothAddress));

        await DisconnectCoreAsync();

        // Prefer Windows' device identity when available because BLE private
        // addresses can rotate. Fall back to the last observed address if needed.
        if (!string.IsNullOrWhiteSpace(deviceInformationId))
        {
            try
            {
                _device = await BluetoothLEDevice.FromIdAsync(deviceInformationId);
            }
            catch
            {
                _device = null;
            }
        }

        if (_device is null && hasAddress)
            _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address);

        if (_device is null)
            throw new InvalidOperationException("Windows could not open this Bluetooth LE device. Make sure it is nearby, available, and not blocked by another connection.");

        _device.ConnectionStatusChanged -= Device_ConnectionStatusChanged;
        _device.ConnectionStatusChanged += Device_ConnectionStatusChanged;

        // Keep a Windows GATT session alive across discovery and SAP CCCD setup.
        // This does not pair, unpair, reset, or replace the phone's bond.
        try
        {
            _gattSession = await GattSession.FromDeviceIdAsync(_device.BluetoothDeviceId);
            if (_gattSession is null)
            {
                _gattSessionSetupNote = "Windows did not provide a GATT session.";
            }
            else if (_gattSession.CanMaintainConnection)
            {
                _gattSession.MaintainConnection = true;
                _gattSessionSetupNote = "Requested a maintained GATT connection through Windows.";
            }
            else
            {
                _gattSessionSetupNote = "Windows GATT session does not support MaintainConnection for this device.";
            }
        }
        catch (Exception ex)
        {
            _gattSessionSetupNote = $"Could not initialize a maintained GATT session: {DescribeException(ex)}";
        }

        try
        {
            var result = await _device.GetGattServicesAsync(BluetoothCacheMode.Uncached);
            if (result.Status != GattCommunicationStatus.Success)
                throw new InvalidOperationException($"Connected to the BLE device, but service discovery returned: {result.Status}.");

            _services.AddRange(result.Services);
        }
        catch
        {
            // Do not retain a half-open device after GATT discovery fails.
            await DisconnectCoreAsync();
            throw;
        }

        var lines = new List<string>
        {
            $"Device: {_device.Name}",
            $"BLE connection: {_device.ConnectionStatus}",
            $"GATT services found: {_services.Count}",
            "",
            "Services and characteristics:"
        };
        if (!string.IsNullOrWhiteSpace(_gattSessionSetupNote))
            lines.Add($"• GATT session: {_gattSessionSetupNote}");
        lines.Add(GetGattLinkSnapshot("After service discovery"));

        foreach (var service in _services)
        {
            lines.Add($"• Service {service.Uuid}");
            try
            {
                var characteristicsResult = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
                if (characteristicsResult.Status != GattCommunicationStatus.Success)
                {
                    lines.Add($"  Could not enumerate characteristics: {characteristicsResult.Status}");
                    continue;
                }

                foreach (var characteristic in characteristicsResult.Characteristics)
                    lines.Add($"  • {characteristic.Uuid} [{characteristic.CharacteristicProperties}]");
            }
            catch (Exception ex)
            {
                lines.Add($"  Characteristic enumeration failed: {ex.Message}");
            }
        }

        lines.Add("");
        lines.Add("Fit3 protocol assessment:");
        var serviceIds = _services.Select(service => service.Uuid).ToHashSet();
        if (serviceIds.Any(uuid => uuid == Guid.Parse("00001a1a-0000-1000-8000-00805f9b34fb")))
            lines.Add("• Samsung 1A1A service is visible; its documented streaming characteristic may require an existing Bluetooth bond.");
        if (serviceIds.Any(uuid => uuid == Guid.Parse("0000fd69-0000-1000-8000-00805f9b34fb")))
            lines.Add("• Samsung FD69 service is visible; no proprietary writes are sent.");
        if (_services.Any(service => service.Uuid.ToString().StartsWith("eedd5e73-", StringComparison.OrdinalIgnoreCase)))
            lines.Add("• A known Fit3 crypto-handshake service family is visible. Its full handshake is not implemented; no guessed keys or payloads are sent.");
        if (_services.Any(service => service.Uuid.ToString().StartsWith("1b7e8251-", StringComparison.OrdinalIgnoreCase)))
            lines.Add("• A known Fit3 accessory-channel service family is visible; protected operations remain unimplemented.");

        var identity = await ReadStandardDeviceIdentityAsync();
        if (!string.IsNullOrWhiteSpace(identity))
            lines.Add($"• Standard device information: {identity}");

        lines.Add("");
        lines.Add("Samsung Accessory Protocol (SAP):");
        try
        {
            lines.AddRange(await StartSapSessionAsync());
        }
        catch (Exception ex)
        {
            lines.Add($"• SAP probe failed without starting pairing/setup: {DescribeException(ex)}");
        }

        lines.Add("");
        lines.Add("• After SAP transport starts, the app performs the documented Fit3 OOBE sequence: WatchInfo, Device Status, locale/time initialization, and a user-agreement acknowledgement after confirmation.");
        lines.Add("• No undocumented NEW_PHONE or watch-reset command is sent; Windows retains its own independent Bluetooth bond.");

        return string.Join(Environment.NewLine, lines);
    }

    private static string DescribeException(Exception ex)
    {
        var message = string.IsNullOrWhiteSpace(ex.Message)
            ? "(Windows provided no exception message)"
            : ex.Message.Trim();
        var details = $"{ex.GetType().FullName ?? ex.GetType().Name}; HRESULT=0x{ex.HResult:X8}; Message={message}";

        if (ex.InnerException is not null)
        {
            var innerMessage = string.IsNullOrWhiteSpace(ex.InnerException.Message)
                ? "(no message)"
                : ex.InnerException.Message.Trim();
            details += $" | Inner={ex.InnerException.GetType().FullName ?? ex.InnerException.GetType().Name}; HRESULT=0x{ex.InnerException.HResult:X8}; Message={innerMessage}";
        }

        return details;
    }

    private async Task<IReadOnlyList<string>> StartSapSessionAsync()
    {
        var service = _services.FirstOrDefault(item => item.Uuid == SapServiceUuid);
        if (service is null)
            return new[] { "• SAP service (1A1A) is not visible in this BLE session." };

        GattCharacteristicsResult result;
        try { result = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached); }
        catch (Exception ex) { return new[] { $"• SAP characteristic discovery threw an error: {DescribeException(ex)}" }; }

        if (result.Status != GattCommunicationStatus.Success)
            return new[] { $"• SAP characteristic discovery failed: {result.Status}." };

        _sapNotifyCharacteristic = result.Characteristics.FirstOrDefault(item => item.Uuid == SapNotifyUuid);
        _sapWriteCharacteristic = result.Characteristics.FirstOrDefault(item => item.Uuid == SapWriteUuid);
        if (_sapNotifyCharacteristic is null || _sapWriteCharacteristic is null)
            return new[]
            {
                "• SAP service is visible, but the expected notify/write characteristics were not both found.",
                $"  Notify characteristic found: {_sapNotifyCharacteristic is not null}; write characteristic found: {_sapWriteCharacteristic is not null}."
            };

        if ((_sapNotifyCharacteristic.CharacteristicProperties & GattCharacteristicProperties.Notify) == 0)
            return new[] { "• SAP notify characteristic does not advertise notification support." };
        if ((_sapWriteCharacteristic.CharacteristicProperties &
             (GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse)) == 0)
            return new[] { "• SAP write characteristic does not advertise a supported write property." };

        lock (_sapDiagnostics) _sapDiagnostics.Clear();
        Volatile.Write(ref _sapHandshakeStarted, 0);
        _sapTransportMtu = 0;
        _sapWatchInfoRequestSent = false;
        _sapWatchInfoResponseReceived = false;
        _sapDeviceStatusRequestSent = false;
        _sapNotificationCapabilityReceived = false;
        _sapSessionCancellation?.Cancel();
        _sapSessionCancellation?.Dispose();
        _sapSessionCancellation = new CancellationTokenSource();
        _sapOobeStage = OobeStage.AwaitingCapability;
        _sapHandshakeCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sapResponseReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            _sapNotifyCharacteristic.ProtectionLevel = GattProtectionLevel.EncryptionAndAuthenticationRequired;
            _sapWriteCharacteristic.ProtectionLevel = GattProtectionLevel.EncryptionAndAuthenticationRequired;
            AddSapDiagnostic("• Requested encrypted + authenticated Windows GATT access for the SAP characteristics.");
        }
        catch (Exception ex)
        {
            return new[]
            {
                "• Windows could not apply the requested SAP GATT protection level.",
                $"  {DescribeException(ex)}"
            };
        }

        _sapNotifyCharacteristic.ValueChanged -= SapNotifyCharacteristic_ValueChanged;
        _sapNotifyCharacteristic.ValueChanged += SapNotifyCharacteristic_ValueChanged;

        var linkBeforeCccd = GetGattLinkSnapshot("Immediately before SAP notification subscription");
        GattWriteResult cccdWriteResult;
        try
        {
            cccdWriteResult = await _sapNotifyCharacteristic
                .WriteClientCharacteristicConfigurationDescriptorWithResultAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify);
        }
        catch (Exception ex)
        {
            _sapNotifyCharacteristic.ValueChanged -= SapNotifyCharacteristic_ValueChanged;
            AddSapDiagnostic(linkBeforeCccd);
            AddSapDiagnostic($"• SAP notification subscription threw a Windows GATT error: {DescribeException(ex)}");
            return GetSapDiagnosticsSnapshot();
        }

        var linkAfterCccd = GetGattLinkSnapshot("Immediately after SAP notification subscription");
        if (cccdWriteResult.Status != GattCommunicationStatus.Success)
        {
            _sapNotifyCharacteristic.ValueChanged -= SapNotifyCharacteristic_ValueChanged;
            AddSapDiagnostic(linkBeforeCccd);
            AddSapDiagnostic($"• SAP notification subscription failed: {cccdWriteResult.Status}.");
            AddSapDiagnostic($"  ATT protocol error: {DescribeGattProtocolError(cccdWriteResult.ProtocolError)}");
            AddSapDiagnostic(linkAfterCccd);
            AddSapDiagnostic("• No SAP setup messages were sent because notifications are not available.");
            return GetSapDiagnosticsSnapshot();
        }

        AddSapDiagnostic(linkAfterCccd);
        AddSapDiagnostic("• SAP notification subscription is active.");
        var handshakeTask = _sapHandshakeCompleted.Task;
        if (await Task.WhenAny(handshakeTask, Task.Delay(TimeSpan.FromSeconds(10))) != handshakeTask)
        {
            AddSapDiagnostic("• No 105-byte SAP capability request arrived within 10 seconds.");
            return GetSapDiagnosticsSnapshot();
        }
        if (!await handshakeTask)
        {
            AddSapDiagnostic("• SAP capability negotiation did not complete; OOBE setup was not started.");
            return GetSapDiagnosticsSnapshot();
        }

        AddSapDiagnostic("• SAP transport is ready; waiting for the documented Fit3 first-run setup sequence.");
        var setupTask = _sapResponseReceived.Task;
        if (await Task.WhenAny(setupTask, Task.Delay(TimeSpan.FromSeconds(120))) != setupTask)
            AddSapDiagnostic("• Fit3 first-run setup did not finish within 120 seconds. Current stage: " + _sapOobeStage + ".");
        else if (!await setupTask)
            AddSapDiagnostic("• Fit3 first-run setup stopped at stage " + _sapOobeStage + "; no reset was sent.");

        return GetSapDiagnosticsSnapshot();
    }

    private async void SapNotifyCharacteristic_ValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        try
        {
            using var reader = DataReader.FromBuffer(args.CharacteristicValue);
            var bytes = new byte[reader.UnconsumedBufferLength];
            reader.ReadBytes(bytes);
            if (bytes.Length == 105 && bytes[0] == 104 && bytes[1] == 0x14)
            {
                await HandleSapCapabilityRequestAsync(bytes);
                return;
            }

            if (TryDecodeSapFrame(bytes, out var serviceId, out var message))
            {
                AddSapDiagnostic($"• SAP frame received from service {serviceId}: {Convert.ToHexString(message)}");
                if (serviceId == 1)
                    await HandleSapOobeResponseAsync(message);
                else if (serviceId == 7)
                    HandleSapNotificationResponse(message);
                else if (serviceId == Fit3HealthProtocol.HealthServiceId)
                    await HandleSapHealthMessageAsync(message);
            }
            else
                AddSapDiagnostic($"• SAP notification received ({bytes.Length} bytes); it was not a recognized capability request or valid single-frame message.");
        }
        catch (Exception ex)
        {
            AddSapDiagnostic($"• SAP notification processing failed: {ex.Message}");
        }
    }

    private async Task HandleSapOobeResponseAsync(byte[] message)
    {
        if (message.Length == 0) return;
        switch (message[0])
        {
            case 0x41 when _sapOobeStage == OobeStage.WaitingForWatchInfo:
            {
                _sapWatchInfoResponseReceived = true;
                var ascii = System.Text.Encoding.ASCII.GetString(message);
                var firmwareMatch = System.Text.RegularExpressions.Regex.Match(ascii, @"R390[A-Z0-9]{7,12}");
                if (firmwareMatch.Success)
                    AddSapDiagnostic($"• Fit3 firmware reported by WatchInfo: {firmwareMatch.Value}");
                await SendSapDeviceStatusRequestAsync();
                break;
            }
            case 0x42 when _sapOobeStage == OobeStage.WaitingForDeviceStatus:
                AddSapDiagnostic("• OOBE Device Status response received; continuing with locale, time, and time-zone initialization.");
                _sapOobeStage = OobeStage.WaitingForInitialSettings;
                await SendSapOobeMessageAsync(BuildOobeInitSettingsRequest(), "OOBE initial settings");
                break;

            case 0x43 when _sapOobeStage == OobeStage.WaitingForInitialSettings:
            {
                AddSapDiagnostic("• OOBE initial settings were acknowledged by the band.");
                var confirm = ConfirmOobeUserAgreementAsync;
                var accepted = confirm is not null && await confirm();
                if (!accepted)
                {
                    _sapOobeStage = OobeStage.StoppedByUser;
                    AddSapDiagnostic("• User-agreement acknowledgement was not sent. Setup remains incomplete; no reset was sent.");
                    _sapResponseReceived?.TrySetResult(false);
                    return;
                }
                _sapOobeStage = OobeStage.WaitingForUserAgreement;
                await SendSapOobeMessageAsync(new byte[] { 0x84, 0x01, 0x01 }, "OOBE user-agreement acknowledgement");
                break;
            }
            case 0x44 when _sapOobeStage == OobeStage.WaitingForUserAgreement:
                _sapOobeStage = OobeStage.Complete;
                AddSapDiagnostic("• Fit3 acknowledged the final first-run user-agreement step.");
                await SendPostSetupSyncAsync();
                AddSapDiagnostic("• Fit3 first-run OOBE sequence completed successfully (WatchInfo, Device Status, initial settings, user agreement) and post-setup initialization was sent.");
                _sapResponseReceived?.TrySetResult(true);
                break;

            default:
                AddSapDiagnostic($"• OOBE response 0x{message[0]:X2} arrived while stage was {_sapOobeStage}; it was not treated as a setup transition.");
                break;
        }
    }

    private async Task SendSapOobeMessageAsync(byte[] message, string description)
    {
        try
        {
            var frame = EncodeSapSingleFrame(1, message, _sapTransportMtu);
            var status = await WriteSapBytesAsync(frame);
            if (status == GattCommunicationStatus.Success)
            {
                AddSapDiagnostic($"• Sent documented {description} message.");
            }
            else
            {
                AddSapDiagnostic($"• {description} write failed: {status}.");
                _sapResponseReceived?.TrySetResult(false);
            }
        }
        catch (Exception ex)
        {
            AddSapDiagnostic($"• {description} could not be encoded or written: {ex.Message}");
            _sapResponseReceived?.TrySetResult(false);
        }
    }

    private async Task SendPostSetupSyncAsync()
    {
        var localeId = GetSamsungLocaleId();
        try
        {
            // Match the companion's post-OOBE initialization: language, call-agent
            // enablement, then a short pause before requesting battery state.
            var languageMessage = new byte[] { 0x01, 0x04, (byte)(localeId & 0xff), (byte)(localeId >> 8) };
            var languageStatus = await WriteSapBytesAsync(EncodeSapSingleFrame(11, languageMessage, _sapTransportMtu));
            AddSapDiagnostic(languageStatus == GattCommunicationStatus.Success
                ? "• Sent post-setup language synchronization."
                : $"• Post-setup language synchronization failed: {languageStatus}.");

            var callStatus = await WriteSapBytesAsync(EncodeSapSingleFrame(3, new byte[] { 0x08, 0x01 }, _sapTransportMtu));
            AddSapDiagnostic(callStatus == GattCommunicationStatus.Success
                ? "• Enabled the Fit3 call-notification agent."
                : $"• Fit3 call-notification agent enablement failed: {callStatus}.");

            await Task.Delay(TimeSpan.FromMilliseconds(300));
            var batteryStatus = await WriteSapBytesAsync(EncodeSapSingleFrame(11, new byte[] { 0x02 }, _sapTransportMtu));
            AddSapDiagnostic(batteryStatus == GattCommunicationStatus.Success
                ? "• Requested the initial Fit3 battery status."
                : $"• Initial Fit3 battery request failed: {batteryStatus}.");

            await Task.Delay(TimeSpan.FromMilliseconds(450));
            var healthStatus = await SendSapHealthMessageAsync(Fit3HealthProtocol.MobileCapabilityRequest);
            AddSapDiagnostic(healthStatus == GattCommunicationStatus.Success
                ? "• Started the Fit3 Health capability exchange."
                : $"• Fit3 Health capability request failed: {healthStatus}.");
            HealthSyncStatusChanged?.Invoke("Waiting for Fit3 health records…");
        }
        catch (Exception ex)
        {
            AddSapDiagnostic($"• Post-setup initialization could not be fully sent: {DescribeException(ex)}");
        }
    }

    private void HandleSapNotificationResponse(byte[] message)
    {
        // Agent 7's capability response is message ID 13. Receiving it confirms
        // that the notification provider has initialized for this SAP session.
        if (message.Length < 2
            || (message[0] & 0x40) == 0
            || (message[0] & 0x3f) != 13)
            return;

        _sapNotificationCapabilityReceived = true;
        AddSapDiagnostic("• Fit3 notification-agent capability response received.");
    }

    private async Task RequestNotificationCapabilityAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The verified companion flow sends this shortly after SAP negotiation,
            // independently of the four-message OOBE exchange.
            await Task.Delay(TimeSpan.FromMilliseconds(650), cancellationToken);
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                if (cancellationToken.IsCancellationRequested || _sapNotificationCapabilityReceived)
                    return;

                var status = await WriteSapBytesAsync(
                    EncodeSapSingleFrame(7, new byte[] { 0x0d }, _sapTransportMtu));
                AddSapDiagnostic(status == GattCommunicationStatus.Success
                    ? $"• Sent Fit3 notification-agent capability request (attempt {attempt}/3)."
                    : $"• Fit3 notification-agent capability request {attempt}/3 failed: {status}.");

                if (attempt < 3 && !_sapNotificationCapabilityReceived)
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            }

            if (!_sapNotificationCapabilityReceived)
                AddSapDiagnostic("• No notification-agent capability response arrived; OOBE completion remains independently verifiable.");
        }
        catch (OperationCanceledException)
        {
            // Expected when the BLE session is closed or replaced.
        }
        catch (Exception ex)
        {
            AddSapDiagnostic($"• Notification-agent initialization failed: {DescribeException(ex)}");
        }
    }

    private static byte[] BuildOobeInitSettingsRequest()
    {
        var now = DateTimeOffset.Now;
        var epochBytes = System.Text.Encoding.ASCII.GetBytes(now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        var offsetSeconds = checked((int)now.Offset.TotalSeconds);
        var absoluteOffset = checked((ushort)Math.Abs(offsetSeconds));
        var localeId = GetSamsungLocaleId();
        var hour24 = !CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("h", StringComparison.OrdinalIgnoreCase);
        var message = new List<byte>
        {
            0x83, 0x01, (byte)(localeId & 0xff), (byte)(localeId >> 8),
            0x02, 0x00, 0x03, checked((byte)epochBytes.Length)
        };
        message.AddRange(epochBytes);
        message.AddRange(new byte[]
        {
            0x04, (byte)(offsetSeconds < 0 ? 1 : 0),
            (byte)(absoluteOffset & 0xff), (byte)(absoluteOffset >> 8),
            0x05, (byte)(hour24 ? 1 : 0)
        });
        return message.ToArray();
    }

    private static ushort GetSamsungLocaleId()
    {
        var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
        return language switch
        {
            "ar" => 0, "az" => 2, "bg" => 4, "ca" => 8, "cs" => 9,
            "da" => 10, "de" => 11, "el" => 12, "en" => 13, "es" => 14,
            "fa" => 17, "fi" => 18, "fr" => 20, "ga" => 21, "hi" => 24,
            "hr" => 25, "hu" => 26, "id" => 28, "is" => 29, "it" => 30,
            "he" => 31, "ja" => 32, "ko" => 37, "lt" => 40, "lv" => 41,
            "mn" => 45, "mr" => 46, "ms" => 47, "nb" => 49, "nl" => 51,
            "pl" => 54, "pt" => 55, "ro" => 56, "ru" => 57, "sk" => 59,
            "sl" => 60, "sr" => 62, "sv" => 63, "th" => 68, "tr" => 69,
            "uk" => 71, "ur" => 72, "vi" => 73, "bn" => 79, _ => 13
        };
    }

    private async Task HandleSapCapabilityRequestAsync(byte[] request)
    {
        if (Interlocked.Exchange(ref _sapHandshakeStarted, 1) != 0)
            return;

        _sapTransportMtu = (request[0x2c] << 8) | request[0x2d];
        AddSapDiagnostic($"• Received SAP capability request (105 bytes); advertised transport MTU: {_sapTransportMtu}.");

        var response = (byte[])request.Clone();
        response[1] = 0x15;
        var replyStatus = await WriteSapBytesAsync(response);
        if (replyStatus != GattCommunicationStatus.Success)
        {
            AddSapDiagnostic($"• SAP capability response write failed: {replyStatus}. The protocol session is not ready.");
            _sapHandshakeCompleted?.TrySetResult(false);
            return;
        }

        AddSapDiagnostic("• Sent the matching SAP capability response (opcode 0x15).");

        // The smallest encoded WatchInfo frame is 17 bytes. Bound the reported
        // transport size to the protocol's documented 4096-byte reassembly limit.
        if (_sapTransportMtu < 17 || _sapTransportMtu > 4096)
        {
            AddSapDiagnostic("• The advertised SAP transport MTU is outside the supported 17–4096 byte range; WatchInfo was not sent.");
            _sapHandshakeCompleted?.TrySetResult(false);
            _sapResponseReceived?.TrySetResult(false);
            return;
        }

        try
        {
            // Companion apps allow the band to process the raw 0x15 capability
            // reply before sending the first framed OOBE request.
            var cancellationToken = _sapSessionCancellation?.Token ?? CancellationToken.None;
            _ = RequestNotificationCapabilityAsync(cancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(220), cancellationToken);

            // Begin the documented Fit3 OOBE sequence with the WatchInfo request.
            _sapOobeStage = OobeStage.WaitingForWatchInfo;
            byte[] watchInfo = { 0x01, 0x04, 0x02, 0x00, 0x00, 0x00, 0x05, 0x00, 0x0e };
            var frame = EncodeSapSingleFrame(1, watchInfo, _sapTransportMtu);
            var watchInfoStatus = await WriteSapBytesAsync(frame);
            _sapWatchInfoRequestSent = watchInfoStatus == GattCommunicationStatus.Success;
            if (_sapWatchInfoRequestSent)
            {
                AddSapDiagnostic("• Sent WatchInfo request; waiting for the band response.");
            }
            else
            {
                AddSapDiagnostic($"• WatchInfo request write failed: {watchInfoStatus}.");
                _sapHandshakeCompleted?.TrySetResult(false);
                _sapResponseReceived?.TrySetResult(false);
                return;
            }
        }
        catch (Exception ex)
        {
            AddSapDiagnostic($"• WatchInfo request could not be encoded or written: {ex.Message}");
            _sapHandshakeCompleted?.TrySetResult(false);
            return;
        }

        _sapHandshakeCompleted?.TrySetResult(true);
    }

    public async Task RequestHealthSyncAsync()
    {
        if (!IsConnected || _sapTransportMtu < 17 || _sapOobeStage != OobeStage.Complete)
        {
            HealthSyncStatusChanged?.Invoke("Connect and finish Fit3 setup before syncing health data.");
            return;
        }

        HealthSyncStatusChanged?.Invoke("Requesting health records from Galaxy Fit3…");
        var result = await SendSapHealthMessageAsync(Fit3HealthProtocol.MobileCapabilityRequest);
        if (result != GattCommunicationStatus.Success)
            HealthSyncStatusChanged?.Invoke($"Could not start Fit3 Health sync: {result}.");
    }

    private async Task HandleSapHealthMessageAsync(byte[] incomingMessage)
    {
        await _healthMessageLock.WaitAsync();
        try
        {
            var message = incomingMessage;
            if (message.Length >= 6 && (message[0] & 0x3F) == 63)
            {
                if (!TryAcceptHealthChunk(message, out var completePayload, out var chunkCount, out var accepted))
                {
                    var reject = Fit3HealthProtocol.BuildLargeDataAcknowledgement(chunkCount, accepted: false);
                    await SendSapHealthMessageAsync(reject);
                    HealthSyncStatusChanged?.Invoke("Fit3 sent an incomplete health-data chunk. Waiting for a retry.");
                    return;
                }

                if (completePayload is null)
                    return;

                // This transport-level receipt only confirms that the chunk payload was
                // reconstructed. The inner SYNC_DATA acknowledgement still waits until
                // Health Connect confirms that the records were written.
                var chunkAck = Fit3HealthProtocol.BuildLargeDataAcknowledgement(chunkCount, accepted: true);
                var chunkAckStatus = await SendSapHealthMessageAsync(chunkAck);
                if (chunkAckStatus != GattCommunicationStatus.Success)
                {
                    HealthSyncStatusChanged?.Invoke($"Fit3 health-data chunk receipt failed: {chunkAckStatus}.");
                    return;
                }
                message = completePayload;
            }

            var emptyPhoneDataResponse = Fit3HealthProtocol.TryCreateEmptyRequestDataResponse(message);
            if (emptyPhoneDataResponse is not null)
            {
                var emptyResponseStatus = await SendSapHealthMessageAsync(emptyPhoneDataResponse);
                AddSapDiagnostic(emptyResponseStatus == GattCommunicationStatus.Success
                    ? "• Replied to Fit3's phone-data request with an empty data set; this Windows companion currently imports Fit3 data rather than sending phone health history back to the band."
                    : $"• Empty phone-data response failed: {emptyResponseStatus}.");
                return;
            }

            if (Fit3HealthProtocol.TryCreateCapabilityResponse(message, out var capabilityResponse,
                    out var requestData, out var capabilityDiagnostic))
            {
                AddSapDiagnostic("• " + capabilityDiagnostic);
                if (capabilityResponse.Length == 0)
                    return;

                var capabilityWrite = await SendSapHealthMessageAsync(capabilityResponse);
                if (capabilityWrite != GattCommunicationStatus.Success)
                {
                    AddSapDiagnostic($"• Fit3 Health capability response write failed: {capabilityWrite}.");
                    HealthSyncStatusChanged?.Invoke("Fit3 Health capability negotiation failed.");
                    return;
                }

                if (requestData)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250));
                    var sequence = NextHealthSequence();
                    var request = Fit3HealthProtocol.BuildRequestData(sequence, DateTimeOffset.UtcNow);
                    var requestStatus = await SendSapHealthMessageAsync(request);
                    AddSapDiagnostic(requestStatus == GattCommunicationStatus.Success
                        ? $"• Requested Fit3 step-history records (sequence {sequence})."
                        : $"• Fit3 step-history request failed: {requestStatus}.");
                    HealthSyncStatusChanged?.Invoke(requestStatus == GattCommunicationStatus.Success
                        ? "Waiting for step records from Fit3…"
                        : "Could not request Fit3 step records.");
                }
                else if (message[0] == 0xA2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(650));
                    var probeStatus = await SendSapHealthMessageAsync(Fit3HealthProtocol.MobileCapabilityRequest);
                    AddSapDiagnostic(probeStatus == GattCommunicationStatus.Success
                        ? "• Sent the Health host-capability probe after GM negotiation."
                        : $"• Health host-capability probe failed: {probeStatus}.");
                }
                return;
            }

            if (!Fit3HealthProtocol.IsSyncDataRequest(message))
            {
                AddSapDiagnostic($"• Fit3 Health message received but not handled by the initial Steps sync: {Convert.ToHexString(message)}");
                return;
            }

            if (!Fit3HealthProtocol.TryParseStepIntervals(message, out var syncSequence,
                    out var intervals, out var parseDiagnostic))
            {
                AddSapDiagnostic("• " + parseDiagnostic);
                HealthSyncStatusChanged?.Invoke("Fit3 sent health data in a format that is not supported yet.");
                return;
            }

            AddSapDiagnostic("• " + parseDiagnostic);
            if (intervals.Count > 0)
            {
                var importer = ImportHealthStepsAsync;
                if (importer is null)
                {
                    HealthSyncStatusChanged?.Invoke("The Android Health Connect bridge is not connected.");
                    return;
                }

                bool imported;
                try
                {
                    imported = await importer(intervals);
                }
                catch (Exception ex)
                {
                    AddSapDiagnostic($"• Health Connect import failed: {DescribeException(ex)}");
                    HealthSyncStatusChanged?.Invoke("Could not save Fit3 steps to Samsung Health. The watch batch was not acknowledged.");
                    return;
                }

                if (!imported)
                {
                    HealthSyncStatusChanged?.Invoke("Health Connect did not confirm the step import. The watch batch was not acknowledged.");
                    return;
                }
            }

            // Only acknowledge the inner data batch after the Android bridge reports
            // a successful Health Connect insert. No local Windows health database is used.
            var acknowledgement = Fit3HealthProtocol.BuildSyncDataSuccessResponse(syncSequence);
            var ackStatus = await SendSapHealthMessageAsync(acknowledgement);
            if (ackStatus == GattCommunicationStatus.Success)
            {
                var savedCount = intervals.Sum(item => item.Count);
                HealthSyncStatusChanged?.Invoke(intervals.Count == 0
                    ? "Fit3 reported no new step intervals."
                    : $"Saved {savedCount:N0} steps across {intervals.Count} intervals to Health Connect. Samsung Health can now import them.");
                AddSapDiagnostic($"• Acknowledged Health SYNC_DATA sequence {syncSequence} after the Health Connect import.");
            }
            else
            {
                HealthSyncStatusChanged?.Invoke($"Steps were imported, but Fit3 did not receive the batch acknowledgement: {ackStatus}.");
            }
        }
        catch (Exception ex)
        {
            AddSapDiagnostic($"• Fit3 Health message processing failed: {DescribeException(ex)}");
            HealthSyncStatusChanged?.Invoke("Fit3 Health sync encountered an error.");
        }
        finally
        {
            _healthMessageLock.Release();
        }
    }

    private bool TryAcceptHealthChunk(
        byte[] message,
        out byte[]? completePayload,
        out int chunkCount,
        out bool accepted)
    {
        completePayload = null;
        chunkCount = 0;
        accepted = false;

        var flag = message[1] & 0x03;
        var number = BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(2, 4));
        if (flag == 0 && number == 0)
        {
            _healthChunkBuffer.SetLength(0);
            _healthNextChunk = 0;
        }

        if (flag is < 0 or > 2 || (flag == 0) != (number == 0)
            || number != (uint)_healthNextChunk
            || _healthNextChunk >= 256
            || _healthChunkBuffer.Length + message.Length - 6 > 1_048_576)
        {
            _healthChunkBuffer.SetLength(0);
            _healthNextChunk = 0;
            chunkCount = checked((int)Math.Min(number, 256));
            return false;
        }

        _healthChunkBuffer.Write(message, 6, message.Length - 6);
        _healthNextChunk++;
        chunkCount = _healthNextChunk;
        if (flag != 2)
        {
            accepted = true;
            return true;
        }

        completePayload = _healthChunkBuffer.ToArray();
        _healthChunkBuffer.SetLength(0);
        _healthNextChunk = 0;
        accepted = completePayload.Length > 0;
        return accepted;
    }

    private int NextHealthSequence()
    {
        _healthSequence = _healthSequence >= 0xFFFF ? 1 : _healthSequence + 1;
        return _healthSequence;
    }

    private async Task<GattCommunicationStatus> SendSapHealthMessageAsync(byte[] message)
    {
        if (_sapTransportMtu < 17)
            return GattCommunicationStatus.Unreachable;

        try
        {
            return await WriteSapBytesAsync(EncodeSapSingleFrame(
                (byte)Fit3HealthProtocol.HealthServiceId, message, _sapTransportMtu));
        }
        catch (Exception ex)
        {
            AddSapDiagnostic($"• Fit3 Health SAP frame could not be encoded: {DescribeException(ex)}");
            return GattCommunicationStatus.ProtocolError;
        }
    }

    private async Task SendSapDeviceStatusRequestAsync()
    {
        if (_sapDeviceStatusRequestSent || _sapTransportMtu < 17)
            return;

        _sapDeviceStatusRequestSent = true;
        _sapOobeStage = OobeStage.WaitingForDeviceStatus;
        await SendSapOobeMessageAsync(new byte[] { 0x02, 0x01, 0x00 }, "OOBE Device Status query");
    }

    private async Task<GattCommunicationStatus> WriteSapBytesAsync(byte[] bytes)
    {
        if (_sapWriteCharacteristic is null)
            return GattCommunicationStatus.Unreachable;

        await _sapWriteLock.WaitAsync();
        try
        {
            using var writer = new DataWriter();
            writer.WriteBytes(bytes);
            var properties = _sapWriteCharacteristic.CharacteristicProperties;
            var option = (properties & GattCharacteristicProperties.Write) != 0
                ? GattWriteOption.WriteWithResponse
                : GattWriteOption.WriteWithoutResponse;
            var result = await _sapWriteCharacteristic.WriteValueWithResultAsync(writer.DetachBuffer(), option);
            if (result.Status == GattCommunicationStatus.Success
                && option == GattWriteOption.WriteWithoutResponse)
            {
                // The Fit3 transport reference recommends pacing no-response writes.
                await Task.Delay(50);
            }
            return result.Status;
        }
        finally
        {
            _sapWriteLock.Release();
        }
    }

    private static byte[] EncodeSapSingleFrame(byte serviceId, byte[] message, int transportMtu)
    {
        var body = new byte[] { 0x00, 0x40, serviceId, serviceId }.Concat(message).ToArray();
        byte[] prefix;
        if (transportMtu < 256)
        {
            if (body.Length > 255)
                throw new InvalidOperationException("SAP short frame is too large.");
            prefix = new[] { (byte)body.Length, (byte)body.Length };
        }
        else
        {
            var length = new[] { (byte)(body.Length >> 8), (byte)(body.Length & 0xff) };
            var crc = SapCrc16(length);
            prefix = length.Concat(new[] { (byte)(crc >> 8), (byte)(crc & 0xff) }).ToArray();
        }

        var bodyCrc = SapCrc16(body);
        var frame = prefix.Concat(body).Concat(new[] { (byte)(bodyCrc >> 8), (byte)(bodyCrc & 0xff) }).ToArray();
        if (frame.Length > transportMtu)
            throw new InvalidOperationException($"SAP WatchInfo frame ({frame.Length} bytes) exceeds the advertised MTU ({transportMtu}).");
        return frame;
    }

    private static bool TryDecodeSapFrame(byte[] frame, out int serviceId, out byte[] message)
    {
        serviceId = 0;
        message = Array.Empty<byte>();
        if (frame.Length < 8)
            return false;

        var shortLength = (int)frame[0];
        var shortPrefix = frame[0] == frame[1] && shortLength + 4 == frame.Length;
        var longLength = (frame[0] << 8) | frame[1];
        var expectedLengthCrc = SapCrc16(new[] { frame[0], frame[1] });
        var longPrefix = frame.Length >= 10 && longLength + 6 == frame.Length
            && frame[2] == (byte)(expectedLengthCrc >> 8)
            && frame[3] == (byte)(expectedLengthCrc & 0xff);

        int prefixLength;
        if (shortPrefix)
            prefixLength = 2;
        else if (longPrefix)
            prefixLength = 4;
        else
            return false;

        var bodyLength = frame.Length - prefixLength - 2;
        if (bodyLength < 4)
            return false;
        var body = frame.Skip(prefixLength).Take(bodyLength).ToArray();
        var expectedBodyCrc = SapCrc16(body);
        if (frame[^2] != (byte)(expectedBodyCrc >> 8) || frame[^1] != (byte)(expectedBodyCrc & 0xff))
            return false;
        if ((body[0] >> 6) != 0 || body[2] != body[3] || ((body[0] >> 1) & 0x03) != 0)
            return false;

        serviceId = body[2];
        message = body.Skip(4).ToArray();
        return true;
    }

    private static ushort SapCrc16(IEnumerable<byte> bytes)
    {
        ushort crc = 0;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xa001) : (ushort)(crc >> 1);
        }
        return crc;
    }

    private void Device_ConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        ConnectionStateChanged?.Invoke(
            sender.BluetoothAddress.ToString("X12"),
            sender.ConnectionStatus == BluetoothConnectionStatus.Connected);
    }

    private static string DescribeGattProtocolError(byte? protocolError)
    {
        if (protocolError is not byte error)
            return "not supplied by Windows";

        var description = error switch
        {
            0x01 => "ATT_INVALID_HANDLE",
            0x02 => "ATT_READ_NOT_PERMITTED",
            0x03 => "ATT_WRITE_NOT_PERMITTED",
            0x05 => "ATT_INSUFFICIENT_AUTHENTICATION",
            0x08 => "ATT_INSUFFICIENT_AUTHORIZATION",
            0x0F => "ATT_INSUFFICIENT_ENCRYPTION",
            >= 0x80 and <= 0x9F => "ATT_APPLICATION_ERROR (vendor/application-defined)",
            _ => "unmapped ATT error"
        };

        return $"0x{error:X2} ({description})";
    }

    private string GetGattLinkSnapshot(string stage)
    {
        var bleStatus = _device?.ConnectionStatus.ToString() ?? "Unavailable";
        if (_gattSession is null)
            return $"• {stage}: BLE={bleStatus}; GATT session unavailable.";

        return $"• {stage}: BLE={bleStatus}; GATT session={_gattSession.SessionStatus}; " +
               $"CanMaintainConnection={_gattSession.CanMaintainConnection}; " +
               $"MaintainConnection={_gattSession.MaintainConnection}; ATT MTU={_gattSession.MaxPduSize}.";
    }

    private void DisposeGattSession()
    {
        if (_gattSession is null)
            return;

        try
        {
            _gattSession.MaintainConnection = false;
        }
        catch
        {
            // Disposal must continue even if Windows has already closed the session.
        }

        _gattSession.Dispose();
        _gattSession = null;
        _gattSessionSetupNote = null;
    }

    private void AddSapDiagnostic(string message)
    {
        lock (_sapDiagnostics)
            _sapDiagnostics.Add(message);
    }

    private string[] GetSapDiagnosticsSnapshot()
    {
        lock (_sapDiagnostics)
            return _sapDiagnostics.ToArray();
    }

    private async Task<string?> ReadStandardDeviceIdentityAsync()
    {
        var service = _services.FirstOrDefault(item =>
            item.Uuid == Guid.Parse("0000180a-0000-1000-8000-00805f9b34fb"));
        if (service is null)
            return null;

        GattCharacteristicsResult result;
        try
        {
            result = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
        }
        catch (Exception ex)
        {
            return $"service present; characteristic discovery failed: {ex.Message}";
        }

        if (result.Status != GattCommunicationStatus.Success)
            return $"service present; characteristic discovery returned {result.Status}";

        var fields = new List<string>();
        foreach (var characteristic in result.Characteristics)
        {
            var label = characteristic.Uuid == Guid.Parse("00002a29-0000-1000-8000-00805f9b34fb") ? "manufacturer"
                : characteristic.Uuid == Guid.Parse("00002a24-0000-1000-8000-00805f9b34fb") ? "model"
                : characteristic.Uuid == Guid.Parse("00002a26-0000-1000-8000-00805f9b34fb") ? "firmware"
                : characteristic.Uuid == Guid.Parse("00002a28-0000-1000-8000-00805f9b34fb") ? "software"
                : null;
            if (label is null || (characteristic.CharacteristicProperties & GattCharacteristicProperties.Read) == 0)
                continue;

            try
            {
                var read = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached);
                if (read.Status != GattCommunicationStatus.Success || read.Value is null)
                    continue;
                using var reader = DataReader.FromBuffer(read.Value);
                var bytes = new byte[reader.UnconsumedBufferLength];
                reader.ReadBytes(bytes);
                var value = System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0', ' ', '\r', '\n');
                if (!string.IsNullOrWhiteSpace(value))
                    fields.Add($"{label} {value}");
            }
            catch
            {
                // Some standard identity fields may be unavailable without affecting BLE connection.
            }
        }

        return fields.Count == 0 ? "service present, no readable identity fields" : string.Join(", ", fields);
    }

    public async Task DisconnectAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        await _sessionLock.WaitAsync();
        try
        {
            if (Volatile.Read(ref _disposed) == 0)
                await DisconnectCoreAsync();
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private Task DisconnectCoreAsync()
    {
        DisposeGattSession();

        if (_sapNotifyCharacteristic is not null)
            _sapNotifyCharacteristic.ValueChanged -= SapNotifyCharacteristic_ValueChanged;
        _sapNotifyCharacteristic = null;
        _sapWriteCharacteristic = null;
        _sapHandshakeCompleted?.TrySetCanceled();
        _sapResponseReceived?.TrySetCanceled();
        _sapHandshakeCompleted = null;
        _sapResponseReceived = null;
        Volatile.Write(ref _sapHandshakeStarted, 0);
        _sapWatchInfoRequestSent = false;
        _sapWatchInfoResponseReceived = false;
        _sapDeviceStatusRequestSent = false;
        _sapNotificationCapabilityReceived = false;
        _sapSessionCancellation?.Cancel();
        _sapSessionCancellation?.Dispose();
        _sapSessionCancellation = null;
        _sapOobeStage = OobeStage.Idle;
        _sapTransportMtu = 0;
        _healthChunkBuffer.SetLength(0);
        _healthNextChunk = 0;
        lock (_sapDiagnostics)
            _sapDiagnostics.Clear();

        foreach (var service in _services)
            service.Dispose();
        _services.Clear();

        if (_device is not null)
        {
            var address = _device.BluetoothAddress.ToString("X12");
            _device.ConnectionStatusChanged -= Device_ConnectionStatusChanged;
            _device.Dispose();
            _device = null;
            ConnectionStateChanged?.Invoke(address, false);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        // Synchronous fallback for callers that cannot await disposal. The
        // window uses DisposeAsync so active WinRT operations finish first.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CleanupResources();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Do not dispose GATT services while an async connection/inspection is
        // still using them. Waiting asynchronously avoids blocking the UI thread.
        await _sessionLock.WaitAsync();
        try
        {
            await DisconnectCoreAsync();
        }
        finally
        {
            CleanupResources();
            _sessionLock.Release();
        }
    }

    private void CleanupResources()
    {
        DisposeGattSession();

        if (_sapNotifyCharacteristic is not null)
            _sapNotifyCharacteristic.ValueChanged -= SapNotifyCharacteristic_ValueChanged;
        _sapNotifyCharacteristic = null;
        _sapWriteCharacteristic = null;
        _sapHandshakeCompleted?.TrySetCanceled();
        _sapResponseReceived?.TrySetCanceled();
        _sapHandshakeCompleted = null;
        _sapResponseReceived = null;
        Volatile.Write(ref _sapHandshakeStarted, 0);
        _sapWatchInfoRequestSent = false;
        _sapWatchInfoResponseReceived = false;
        _sapDeviceStatusRequestSent = false;
        _sapNotificationCapabilityReceived = false;
        _sapSessionCancellation?.Cancel();
        _sapSessionCancellation?.Dispose();
        _sapSessionCancellation = null;
        _sapTransportMtu = 0;

        foreach (var service in _services)
            service.Dispose();
        _services.Clear();

        if (_device is not null)
        {
            _device.ConnectionStatusChanged -= Device_ConnectionStatusChanged;
            _device.Dispose();
            _device = null;
        }
    }
}
