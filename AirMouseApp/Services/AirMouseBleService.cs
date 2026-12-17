using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using AirMouseApp.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace AirMouseApp.Services;

public sealed record DiscoveredAirMouse(
    ulong Address,
    string Name,
    short Rssi,
    bool IsPaired,
    bool IsConnected)
{
    public string FormattedAddress =>
        string.Join(":", Enumerable.Range(0, 6).Select(i => ((Address >> ((5 - i) * 8)) & 0xFF).ToString("X2")));

    public string MacHexNoColons =>
        string.Concat(Enumerable.Range(0, 6).Select(i => ((Address >> ((5 - i) * 8)) & 0xFF).ToString("x2")));

    public string DisplayLabel => $"{Name} ({FormattedAddress}) {(IsConnected ? "[Connected]" : IsPaired ? "[Paired]" : $"[RSSI {Rssi}]")}";
}

public sealed class AirMouseBleService : IDisposable
{
    public static readonly Guid BatterySvcUuid   = Guid.Parse("0000180f-0000-1000-8000-00805f9b34fb");
    public static readonly Guid BatteryLevelUuid = Guid.Parse("00002a19-0000-1000-8000-00805f9b34fb");
    public static readonly Guid HidServiceUuid   = Guid.Parse("00001812-0000-1000-8000-00805f9b34fb");

    private readonly VendorHidTransport _vendorHid = new();
    private BluetoothLEDevice? _device;
    private GattSession? _session;
    private GattDeviceService? _batteryService;
    private TaskCompletionSource<(byte Code, byte Pct)>? _otaAckTcs;
    private IProgress<(int Pct, string Status)>? _otaProgress;

    public bool IsConnected => _device?.ConnectionStatus == BluetoothConnectionStatus.Connected;
    public ulong? ConnectedAddress => _device?.BluetoothAddress;
    public string? ConnectedName => _device?.Name;
    public bool HasConfigService => _vendorHid.IsOpen;
    public bool HasTelemetryService => _vendorHid.IsOpen;
    public bool HasOtaService => _vendorHid.IsOpen;

    public event Action<bool>? ConnectionStatusChanged;
    public event Action<AirMouseConfig>? ConfigNotificationReceived;
    public event Action<TelemetrySample>? TelemetryReceived;
    public event Action<byte[], bool>? MacroConfigReceived;
    public event Action<byte>? CalStatusReceived;
    public event Action<string>? LogMessage;

    public AirMouseBleService()
    {
        _vendorHid.TelemetryReceived += sample =>
        {
            TelemetryReceived?.Invoke(sample);
        };
        _vendorHid.MacroConfigReceived += (macros, macroMode) =>
        {
            MacroConfigReceived?.Invoke(macros, macroMode);
        };
        _vendorHid.CalStatusReceived += code =>
        {
            CalStatusReceived?.Invoke(code);
        };
        _vendorHid.OtaStatusReceived += (code, pct) =>
        {
            if (code == 0x02)
            {
                _otaProgress?.Report((pct, $"ESP32 flashed {pct}%"));
            }
            else if (code == 0x01 || code == 0x03 || code == 0x04 || code == 0xFF)
            {
                _otaAckTcs?.TrySetResult((code, pct));
            }
        };
    }

    public async Task<List<DiscoveredAirMouse>> ScanDevicesAsync(TimeSpan scanDuration, CancellationToken ct = default)
    {
        var results = new Dictionary<ulong, DiscoveredAirMouse>();

        var selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
        var pairedInfos = await DeviceInformation.FindAllAsync(selector);
        foreach (var info in pairedInfos)
        {
            try
            {
                using var dev = await BluetoothLEDevice.FromIdAsync(info.Id);
                if (dev == null) continue;
                bool nameMatch = !string.IsNullOrWhiteSpace(dev.Name) &&
                                 (dev.Name.Contains("Air Mouse", StringComparison.OrdinalIgnoreCase) ||
                                  dev.Name.Contains("ESP32", StringComparison.OrdinalIgnoreCase));
                if (!nameMatch) continue;

                results[dev.BluetoothAddress] = new DiscoveredAirMouse(
                    dev.BluetoothAddress,
                    string.IsNullOrWhiteSpace(dev.Name) ? "ESP32 Air Mouse" : dev.Name,
                    0,
                    dev.DeviceInformation.Pairing.IsPaired,
                    dev.ConnectionStatus == BluetoothConnectionStatus.Connected);
            }
            catch { }
        }

        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (_, args) =>
        {
            string localName = args.Advertisement.LocalName ?? string.Empty;
            bool matchesName = localName.Contains("Air Mouse", StringComparison.OrdinalIgnoreCase) ||
                               localName.Contains("ESP32", StringComparison.OrdinalIgnoreCase);
            bool matchesHid = args.Advertisement.ServiceUuids.Contains(HidServiceUuid);
            if (!matchesName && !matchesHid) return;

            lock (results)
            {
                if (results.TryGetValue(args.BluetoothAddress, out var existing))
                {
                    string bestName = !string.IsNullOrWhiteSpace(localName) ? localName : existing.Name;
                    results[args.BluetoothAddress] = existing with { Name = bestName, Rssi = args.RawSignalStrengthInDBm };
                }
                else if (matchesName)
                {
                    results[args.BluetoothAddress] = new DiscoveredAirMouse(
                        args.BluetoothAddress, localName, args.RawSignalStrengthInDBm, false, false);
                }
            }
        };

        watcher.Start();
        try
        {
            await Task.Delay(scanDuration, ct);
        }
        finally
        {
            watcher.Stop();
        }

        return results.Values
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.IsPaired)
            .ThenByDescending(d => d.Rssi)
            .ToList();
    }

    public async Task<(bool Ok, AirMouseConfig? Config, byte? BatteryPct, string Message)> ConnectAsync(
        ulong address,
        bool forceRepair = false)
    {
        Disconnect();

        _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
        if (_device == null)
        {
            return (false, null, null, "Could not open BluetoothLEDevice.");
        }

        _device.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;

        var pairing = _device.DeviceInformation.Pairing;
        if (forceRepair && pairing.IsPaired)
        {
            LogMessage?.Invoke("Unpairing existing Windows BLE bond...");
            var unpairRes = await pairing.UnpairAsync();
            LogMessage?.Invoke($"Unpair result: {unpairRes.Status}");
            await Task.Delay(1200);
            _device.Dispose();
            _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
            if (_device == null) return (false, null, null, "Device lost after unpair.");
            _device.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;
            pairing = _device.DeviceInformation.Pairing;
        }

        if (!pairing.IsPaired && pairing.CanPair)
        {
            LogMessage?.Invoke("Pairing with ESP32 Air Mouse (Just Works)...");
            var custom = pairing.Custom;
            void OnPairingRequested(DeviceInformationCustomPairing _, DevicePairingRequestedEventArgs args) => args.Accept();

            custom.PairingRequested += OnPairingRequested;
            try
            {
                var pairRes = await custom.PairAsync(DevicePairingKinds.ConfirmOnly, DevicePairingProtectionLevel.Default);
                LogMessage?.Invoke($"Pairing result: {pairRes.Status}");
                if (pairRes.Status != DevicePairingResultStatus.Paired &&
                    pairRes.Status != DevicePairingResultStatus.AlreadyPaired)
                {
                    return (false, null, null, $"BLE pairing failed: {pairRes.Status}");
                }
            }
            finally
            {
                custom.PairingRequested -= OnPairingRequested;
            }

            await Task.Delay(1200);
        }

        _session = await GattSession.FromDeviceIdAsync(_device.BluetoothDeviceId);
        if (_session != null)
        {
            _session.MaintainConnection = true;
        }

        byte? batteryPct = null;
        var gattResult = await _device.GetGattServicesForUuidAsync(BatterySvcUuid, BluetoothCacheMode.Uncached);
        if (gattResult.Status == GattCommunicationStatus.Success && gattResult.Services.Count > 0)
        {
            _batteryService = gattResult.Services[0];
            var bChars = await _batteryService.GetCharacteristicsForUuidAsync(BatteryLevelUuid, BluetoothCacheMode.Uncached);
            if (bChars.Status == GattCommunicationStatus.Success && bChars.Characteristics.Count > 0)
            {
                var bRead = await bChars.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached);
                if (bRead.Status == GattCommunicationStatus.Success && bRead.Value.Length > 0)
                {
                    batteryPct = bRead.Value.ToArray()[0];
                }
            }
        }

        // Open Win32 Vendor HID Collection (UsagePage 0xFF00) for Config + 3D Telemetry + OTA
        string macHex = string.Concat(Enumerable.Range(0, 6).Select(i => ((address >> ((5 - i) * 8)) & 0xFF).ToString("x2")));
        bool vendorOpened = _vendorHid.TryOpen(macHex);
        if (!vendorOpened)
        {
            // Give Windows PnP a moment after fresh pairing to bind the Vendor HID node
            await Task.Delay(1000);
            vendorOpened = _vendorHid.TryOpen(macHex);
        }

        AirMouseConfig? loadedConfig = vendorOpened ? _vendorHid.ReadConfig() : null;
        if (vendorOpened)
        {
            await _vendorHid.SendVendorCommandAsync(0x15); // Sync Macro Pad layer
        }
        if (loadedConfig != null)
        {
            ConfigNotificationReceived?.Invoke(loadedConfig);
        }

        ConnectionStatusChanged?.Invoke(IsConnected);
        string note = vendorOpened
            ? "Connected with Live 3D Telemetry, Config (NVS) & BLE OTA ready."
            : "Connected as HID Mouse (Vendor HID node not found — click Re-Pair if you just flashed v2.2).";
        return (true, loadedConfig, batteryPct, note);
    }

    public Task<(bool Ok, string Message)> SaveConfigAsync(AirMouseConfig config)
    {
        if (!_vendorHid.IsOpen)
        {
            return Task.FromResult((false, "Vendor HID interface not open (flash v2.2 & Re-Pair)."));
        }

        bool ok = _vendorHid.WriteConfig(config);
        return Task.FromResult(ok
            ? (true, "Saved to ESP32 NVS.")
            : (false, "HidD_SetFeature failed — check connection and try again."));
    }

    public Task<bool> CaptureGripZeroAsync() => _vendorHid.SendVendorCommandAsync(0x11);
    public Task<bool> AlignForwardAxisAsync() => _vendorHid.SendVendorCommandAsync(0x16);
    public Task<bool> ToggleDwellAsync(byte dwellUnits = 255) => _vendorHid.SendVendorCommandAsync(0x17, [dwellUnits]);
    public Task<bool> RecenterBiasAsync() => _vendorHid.SendVendorCommandAsync(0x10);
    public Task<bool> SleepNowAsync() => _vendorHid.SendVendorCommandAsync(0x12);
    public Task<bool> SetModeAsync(bool macroMode) =>
        _vendorHid.SendVendorCommandAsync(0x13, [macroMode ? (byte)1 : (byte)0]);
    public Task<bool> SaveMacroPadAsync(byte[] macroActions) =>
        _vendorHid.SendVendorCommandAsync(0x14, macroActions);
    public Task<bool> RequestMacroPadAsync() => _vendorHid.SendVendorCommandAsync(0x15);

    public async Task<(bool Ok, string Message)> PerformOtaAsync(
        string binPath,
        IProgress<(int Pct, string Status)> progress,
        CancellationToken ct)
    {
        if (!_vendorHid.IsOpen)
        {
            return (false, "Vendor HID interface not open (flash v2.2 over USB once first).");
        }
        if (!File.Exists(binPath))
        {
            return (false, "Firmware .bin file not found.");
        }

        byte[] firmware = await File.ReadAllBytesAsync(binPath, ct);
        if (firmware.Length < 4096)
        {
            return (false, "Firmware .bin file looks too small/invalid.");
        }

        _otaProgress = progress;
        _otaAckTcs = new TaskCompletionSource<(byte Code, byte Pct)>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            progress.Report((0, $"Starting OTA ({firmware.Length:N0} bytes)..."));
            await _vendorHid.SendVendorCommandAsync(0x01, BitConverter.GetBytes((uint)firmware.Length), ct);

            var ack = await _otaAckTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            if (ack.Code != 0x01)
            {
                return (false, $"ESP32 rejected OTA start (code={ack.Code}, err={ack.Pct}).");
            }

            const int chunkMax = 60;
            int offset = 0;
            while (offset < firmware.Length)
            {
                ct.ThrowIfCancellationRequested();
                int len = Math.Min(chunkMax, firmware.Length - offset);
                var chunk = new byte[len];
                Buffer.BlockCopy(firmware, offset, chunk, 0, len);

                bool sent = await _vendorHid.SendVendorCommandAsync(0x02, chunk, ct);
                if (!sent)
                {
                    await _vendorHid.SendVendorCommandAsync(0x04, null, CancellationToken.None);
                    return (false, $"OTA chunk write failed at {offset}.");
                }
                offset += len;

                int pct = (int)((offset * 100L) / firmware.Length);
                progress.Report((pct, $"Uploading {offset:N0} / {firmware.Length:N0} bytes ({pct}%)"));
            }

            _otaAckTcs = new TaskCompletionSource<(byte Code, byte Pct)>(TaskCreationOptions.RunContinuationsAsynchronously);
            await _vendorHid.SendVendorCommandAsync(0x03, null, ct);

            var finAck = await _otaAckTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (finAck.Code != 0x03)
            {
                return (false, $"ESP32 OTA verification failed (code={finAck.Code}, err={finAck.Pct}).");
            }

            progress.Report((100, "OTA complete! ESP32 is rebooting..."));
            return (true, "Firmware updated over BLE! ESP32 is rebooting.");
        }
        catch (OperationCanceledException)
        {
            await _vendorHid.SendVendorCommandAsync(0x04, null, CancellationToken.None);
            return (false, "OTA cancelled.");
        }
        finally
        {
            _otaProgress = null;
            _otaAckTcs = null;
        }
    }

    private void OnDeviceConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        ConnectionStatusChanged?.Invoke(sender.ConnectionStatus == BluetoothConnectionStatus.Connected);
    }

    public void Disconnect()
    {
        _vendorHid.Close();
        _batteryService?.Dispose(); _batteryService = null;
        _session?.Dispose(); _session = null;

        if (_device != null)
        {
            _device.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
            _device.Dispose();
            _device = null;
        }
        ConnectionStatusChanged?.Invoke(false);
    }

    public void Dispose() => Disconnect();
}
