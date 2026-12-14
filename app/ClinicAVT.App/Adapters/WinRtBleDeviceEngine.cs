using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using ClinicAVT.App.Core.Ports;
using ClinicAVT.App.Core.Telemetry;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace ClinicAVT.App.Adapters;

public sealed class WinRtBleDeviceEngine : IDeviceEngine
{
    private static readonly Guid HrServiceUuid = Guid.Parse("0000180d-0000-1000-8000-00805f9b34fb");
    private static readonly Guid HrMeasurementUuid = Guid.Parse("00002a37-0000-1000-8000-00805f9b34fb");
    private static readonly Guid BatteryLevelUuid = Guid.Parse("00002a19-0000-1000-8000-00805f9b34fb");

    private static readonly Guid BpServiceUuid = Guid.Parse("00001810-0000-1000-8000-00805f9b34fb");
    private static readonly Guid BpMeasurementUuid = Guid.Parse("00002a35-0000-1000-8000-00805f9b34fb");
    private static readonly Guid CurrentTimeUuid = Guid.Parse("00002a2b-0000-1000-8000-00805f9b34fb");

    private readonly List<DetailedClinicalAlert> _manualAlerts = new();
    private readonly string _polarAddrFilter;
    private readonly string _omronAddrFilter;

    private BluetoothLEAdvertisementWatcher? _watcher;
    private CancellationTokenSource? _cts;
    private Task? _ecgTask;
    private TaskCompletionSource<bool>? _bpSyncTcs;

    private int _polarBusy;
    private int _omronBusy;
    private bool _polarConnected;
    private int _polarBattery;
    private long _omronLastSyncUs;

    private int _hrBpm;
    private int _spo2Pct = 98;
    private int _bpSys;
    private int _bpDia;
    private double _sqi;

    public string Scenario => "live_ble";
    public bool IsConnected => true;
    public string? LastError { get; private set; }
    public CircularTelemetryBuffer EcgBuffer { get; } = new(130.0, 3600);
    public CircularTelemetryBuffer Spo2Buffer { get; } = new(1.0, 3600);
    public ClinicalSafetyGuardrail Guardrail { get; } = new();
    public IReadOnlyList<DetailedClinicalAlert> ManualAlerts => _manualAlerts;

    public event EventHandler? Updated;

    public WinRtBleDeviceEngine()
    {
        _polarAddrFilter = (Environment.GetEnvironmentVariable("CLINICAVT_POLAR_ADDR") ?? "").Trim().ToUpperInvariant();
        _omronAddrFilter = (Environment.GetEnvironmentVariable("CLINICAVT_OMRON_ADDR") ?? "").Trim().ToUpperInvariant();
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        if (_watcher is not null) return Task.CompletedTask;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        _watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        _watcher.Received += OnAdvertisementReceived;
        _watcher.Start();

        _ecgTask = Task.Run(() => EcgRenderLoopAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        string mac = FormatMac(args.BluetoothAddress);
        string name = args.Advertisement.LocalName ?? "";
        var uuids = args.Advertisement.ServiceUuids;

        bool isPolar = !string.IsNullOrEmpty(_polarAddrFilter)
            ? mac == _polarAddrFilter
            : uuids.Contains(HrServiceUuid) && name.Contains("polar", StringComparison.OrdinalIgnoreCase);

        bool isOmron = !string.IsNullOrEmpty(_omronAddrFilter)
            ? mac == _omronAddrFilter
            : uuids.Contains(BpServiceUuid)
              || name.StartsWith("blesmart_0000", StringComparison.OrdinalIgnoreCase)
              || name.Contains("hem-7600t", StringComparison.OrdinalIgnoreCase);

        if (isPolar && Interlocked.CompareExchange(ref _polarBusy, 1, 0) == 0)
        {
            _ = Task.Run(() => RunPolarSessionAsync(args.BluetoothAddress));
        }
        else if (isOmron && Interlocked.CompareExchange(ref _omronBusy, 1, 0) == 0)
        {
            _ = Task.Run(() => RunOmronSessionAsync(args.BluetoothAddress));
        }
    }

    private async Task RunPolarSessionAsync(ulong btAddress, CancellationToken ct = default)
    {
        BluetoothLEDevice? device = null;
        GattDeviceService? hrService = null;
        GattCharacteristic? hrChar = null;
        var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            device = await BluetoothLEDevice.FromBluetoothAddressAsync(btAddress);
            if (device is null) return;

            device.ConnectionStatusChanged += (d, _) =>
            {
                if (d.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                    disconnected.TrySetResult(true);
            };

            var servicesRes = await device.GetGattServicesForUuidAsync(HrServiceUuid, BluetoothCacheMode.Uncached);
            hrService = servicesRes.Services.Count > 0 ? servicesRes.Services[0] : null;
            if (hrService is null) return;

            var charsRes = await hrService.GetCharacteristicsForUuidAsync(HrMeasurementUuid, BluetoothCacheMode.Uncached);
            hrChar = charsRes.Characteristics.Count > 0 ? charsRes.Characteristics[0] : null;
            if (hrChar is null) return;

            // Optional battery level
            var battSvcRes = await device.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached);
            if (battSvcRes.Services.Count > 0)
            {
                using var battSvc = battSvcRes.Services[0];
                var battCharRes = await battSvc.GetCharacteristicsForUuidAsync(BatteryLevelUuid, BluetoothCacheMode.Uncached);
                if (battCharRes.Characteristics.Count > 0)
                {
                    var readRes = await battCharRes.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached);
                    if (readRes.Status == GattCommunicationStatus.Success && readRes.Value.Length > 0)
                        _polarBattery = readRes.Value.ToArray()[0];
                }
            }

            hrChar.ValueChanged += OnPolarHrValueChanged;
            var status = await hrChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify);

            if (status == GattCommunicationStatus.Success)
            {
                _polarConnected = true;
                LastError = null;
                Updated?.Invoke(this, EventArgs.Empty);
                await disconnected.Task.WaitAsync(ct);
            }
        }
        catch (Exception ex)
        {
            LastError = $"Polar BLE: {ex.Message}";
        }
        finally
        {
            if (hrChar is not null) hrChar.ValueChanged -= OnPolarHrValueChanged;
            hrService?.Dispose();
            device?.Dispose();
            _polarConnected = false;
            _sqi = 0.0;
            Updated?.Invoke(this, EventArgs.Empty);
            await Task.Delay(3000, ct);
            Interlocked.Exchange(ref _polarBusy, 0);
        }
    }

    private void OnPolarHrValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        byte[] data = args.CharacteristicValue.ToArray();
        if (data.Length < 2) return;

        byte flags = data[0];
        bool hrUint16 = (flags & 0x01) != 0;
        bool contactSupported = (flags & 0x04) != 0;
        bool contactDetected = (flags & 0x02) != 0;

        int hr = (hrUint16 && data.Length >= 3)
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1, 2))
            : data[1];

        long tUs = MonotonicClock.NowUs();
        _hrBpm = hr;
        bool goodContact = !contactSupported || contactDetected;
        _sqi = (goodContact && hr > 0) ? 0.96 : 0.25;

        Spo2Buffer.Append(tUs, _spo2Pct, _sqi);
        if (hr > 0) Guardrail.Evaluate(tUs, _hrBpm, _spo2Pct, _sqi);
        Updated?.Invoke(this, EventArgs.Empty);
    }

    private async Task RunOmronSessionAsync(ulong btAddress, CancellationToken ct = default)
    {
        BluetoothLEDevice? device = null;
        GattDeviceService? bpService = null;
        GattCharacteristic? bpChar = null;
        var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            device = await BluetoothLEDevice.FromBluetoothAddressAsync(btAddress);
            if (device is null) return;

            // Write Current Time (0x2A2B) to satisfy Omron bonding handshake
            var ctsRes = await device.GetGattServicesForUuidAsync(GattServiceUuids.CurrentTime, BluetoothCacheMode.Uncached);
            if (ctsRes.Services.Count > 0)
            {
                using var ctsSvc = ctsRes.Services[0];
                var ctCharRes = await ctsSvc.GetCharacteristicsForUuidAsync(CurrentTimeUuid, BluetoothCacheMode.Uncached);
                if (ctCharRes.Characteristics.Count > 0)
                {
                    await ctCharRes.Characteristics[0].WriteValueAsync(BuildCurrentTimeBytes().AsBuffer(), GattWriteOption.WriteWithResponse);
                }
            }

            var bpSvcRes = await device.GetGattServicesForUuidAsync(BpServiceUuid, BluetoothCacheMode.Uncached);
            bpService = bpSvcRes.Services.Count > 0 ? bpSvcRes.Services[0] : null;
            if (bpService is null) return;

            var bpCharRes = await bpService.GetCharacteristicsForUuidAsync(BpMeasurementUuid, BluetoothCacheMode.Uncached);
            bpChar = bpCharRes.Characteristics.Count > 0 ? bpCharRes.Characteristics[0] : null;
            if (bpChar is null) return;

            bpChar.ValueChanged += (_, args) =>
            {
                byte[] data = args.CharacteristicValue.ToArray();
                if (data.Length < 7) return;
                _bpSys = (int)Math.Round(ParseSfloat(data.AsSpan(1, 2)));
                _bpDia = (int)Math.Round(ParseSfloat(data.AsSpan(3, 2)));
                _omronLastSyncUs = MonotonicClock.NowUs();
                _bpSyncTcs?.TrySetResult(true);
                received.TrySetResult(true);
                Updated?.Invoke(this, EventArgs.Empty);
            };

            // Omron 0x2A35 uses Indications
            await bpChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Indicate);

            var timeoutTask = Task.Delay(8000, ct);
            if (await Task.WhenAny(received.Task, timeoutTask) == received.Task)
            {
                await Task.Delay(1500, ct); // Drain remaining queued cuff readings
            }
        }
        catch (Exception ex)
        {
            LastError = $"Omron BLE: {ex.Message}";
        }
        finally
        {
            bpService?.Dispose();
            device?.Dispose();
            await Task.Delay(6000, ct);
            Interlocked.Exchange(ref _omronBusy, 0);
        }
    }

    private async Task EcgRenderLoopAsync(CancellationToken ct)
    {
        double dt = 1.0 / 130.0;
        double tSec = 0.0;
        int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            long tUs = MonotonicClock.NowUs();
            if (_polarConnected && _hrBpm > 0)
            {
                bool noisy = _sqi < 0.85;
                var (mv, isRPeak) = EcgSynthesizer.Synthesize(tSec, _hrBpm, noisy);
                EcgBuffer.Append(tUs, mv, _sqi);
                if (isRPeak && !noisy) Guardrail.RecordRPeak(tUs);
                if (tick % 13 == 0) Updated?.Invoke(this, EventArgs.Empty);
            }
            tick++;
            tSec += dt;
            await Task.Delay(TimeSpan.FromSeconds(dt), ct);
        }
    }

    public VitalsFrame GetLatestVitals()
    {
        long nowUs = MonotonicClock.NowUs();
        var alerts = Guardrail.Evaluate(nowUs, _hrBpm, _spo2Pct, _sqi)
            .Concat(_manualAlerts)
            .Select(a => a.ToSummary())
            .ToList();

        return new VitalsFrame(nowUs, Scenario, _hrBpm, _spo2Pct, _bpSys, _bpDia, _sqi, alerts);
    }

    public IReadOnlyList<PeripheralInfo> GetRegistry() => new[]
    {
        new PeripheralInfo("polar-h10", "Polar H10 ECG Strap", "BLE GATT 0x180D", _polarBattery, _sqi, _polarConnected),
        new PeripheralInfo("omron-evolv", "Omron Evolv BP Cuff", "BLE GATT 0x1810", 100, _bpSys > 0 ? 1.0 : 0.0, _omronBusy == 1 || _bpSys > 0),
        new PeripheralInfo("littmann-core", "Littmann CORE Stethoscope", "BLE GATT", 0, 0.0, false),
    };

    public Task SetScenarioAsync(string scenario, CancellationToken ct = default) => Task.CompletedTask;

    public async Task<Dictionary<string, object>> TriggerReadingAsync(string deviceType, CancellationToken ct = default)
    {
        long tUs = MonotonicClock.NowUs();
        if (deviceType == "blood_pressure")
        {
            _bpSyncTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Task.WhenAny(_bpSyncTcs.Task, Task.Delay(20_000, ct));
            int map = _bpSys > 0 ? (int)Math.Round(_bpDia + (_bpSys - _bpDia) / 3.0) : 0;
            return new Dictionary<string, object>
            {
                ["device"] = "Omron Evolv",
                ["BP_sys"] = _bpSys,
                ["BP_dia"] = _bpDia,
                ["MAP"] = map,
                ["t_mono_us"] = _omronLastSyncUs > 0 ? _omronLastSyncUs : tUs
            };
        }

        return new Dictionary<string, object>
        {
            ["device"] = "Littmann CORE Digital Stethoscope",
            ["sample_rate_hz"] = 4000,
            ["finding"] = "Connect Littmann CORE via BLE to capture auscultation",
            ["t_mono_us"] = tUs
        };
    }

    public void AddManualAlert(DetailedClinicalAlert alert) => _manualAlerts.Add(alert);

    private static double ParseSfloat(ReadOnlySpan<byte> raw)
    {
        ushort val = BinaryPrimitives.ReadUInt16LittleEndian(raw);
        int mantissa = val & 0x0FFF;
        if (mantissa >= 0x0800) mantissa -= 0x1000;
        int exponent = val >> 12;
        if (exponent >= 0x08) exponent -= 0x10;
        return mantissa * Math.Pow(10, exponent);
    }

    private static byte[] BuildCurrentTimeBytes()
    {
        var now = DateTime.Now;
        byte[] buf = new byte[10];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), (ushort)now.Year);
        buf[2] = (byte)now.Month;
        buf[3] = (byte)now.Day;
        buf[4] = (byte)now.Hour;
        buf[5] = (byte)now.Minute;
        buf[6] = (byte)now.Second;
        buf[7] = (byte)(now.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)now.DayOfWeek);
        buf[8] = 0;
        buf[9] = 1;
        return buf;
    }

    private static string FormatMac(ulong addr) =>
        string.Join(":", Enumerable.Range(0, 6).Reverse().Select(i => ((addr >> (i * 8)) & 0xFF).ToString("X2", CultureInfo.InvariantCulture)));

    public async ValueTask DisposeAsync()
    {
        _watcher?.Stop();
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }
    }
}