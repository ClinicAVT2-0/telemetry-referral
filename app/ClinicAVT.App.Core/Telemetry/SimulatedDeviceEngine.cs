using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClinicAVT.App.Core.Ports;

namespace ClinicAVT.App.Core.Telemetry;

public sealed record PeripheralInfo(
    string DeviceId,
    string Name,
    string Protocol,
    int BatteryPct,
    double Sqi,
    bool Connected);

public interface IDeviceEngine : IAsyncDisposable
{
    string Scenario { get; }
    bool IsConnected { get; }
    string? LastError { get; }
    CircularTelemetryBuffer EcgBuffer { get; }
    CircularTelemetryBuffer Spo2Buffer { get; }
    ClinicalSafetyGuardrail Guardrail { get; }
    IReadOnlyList<DetailedClinicalAlert> ManualAlerts { get; }

    event EventHandler? Updated;

    Task StartAsync(CancellationToken ct = default);
    VitalsFrame GetLatestVitals();
    IReadOnlyList<PeripheralInfo> GetRegistry();
    Task SetScenarioAsync(string scenario, CancellationToken ct = default);
    Task<Dictionary<string, object>> TriggerReadingAsync(string deviceType, CancellationToken ct = default);
    void AddManualAlert(DetailedClinicalAlert alert);
}

public static class EcgSynthesizer
{
    public static (double Mv, bool IsRPeak) Synthesize(double tSec, int hrBpm, bool noisy = false)
    {
        double period = 60.0 / Math.Max(hrBpm, 25);
        double phase = (tSec % period) / period;

        double p = 0.12 * Math.Exp(-Math.Pow(phase - 0.16, 2) / (2 * 0.018 * 0.018));
        double q = -0.15 * Math.Exp(-Math.Pow(phase - 0.30, 2) / (2 * 0.006 * 0.006));
        double r = 1.15 * Math.Exp(-Math.Pow(phase - 0.32, 2) / (2 * 0.007 * 0.007));
        double s = -0.25 * Math.Exp(-Math.Pow(phase - 0.34, 2) / (2 * 0.007 * 0.007));
        double t = 0.28 * Math.Exp(-Math.Pow(phase - 0.56, 2) / (2 * 0.032 * 0.032));

        double mv = p + q + r + s + t;
        if (noisy)
        {
            mv += 0.85 * Math.Sin(2 * Math.PI * 17.0 * tSec) + 0.35 * Math.Cos(2 * Math.PI * 43.0 * tSec);
        }

        bool isRPeak = Math.Abs(phase - 0.32) < (0.5 / (130.0 * period));
        return (Math.Round(mv, 4), isRPeak);
    }
}

public sealed class SimulatedDeviceEngine : IDeviceEngine
{
    private readonly List<DetailedClinicalAlert> _manualAlerts = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private int _baseHr = 72;
    private int _baseSpo2 = 98;
    private double _baseSqi = 0.97;

    private int _hrBpm = 72;
    private int _spo2Pct = 98;
    private int _bpSys = 122;
    private int _bpDia = 78;
    private double _sqi = 0.97;

    public string Scenario { get; private set; } = "normal";
    public bool IsConnected => true;
    public string? LastError => null;
    public CircularTelemetryBuffer EcgBuffer { get; } = new(130.0, 3600);
    public CircularTelemetryBuffer Spo2Buffer { get; } = new(1.0, 3600);
    public ClinicalSafetyGuardrail Guardrail { get; } = new();
    public IReadOnlyList<DetailedClinicalAlert> ManualAlerts => _manualAlerts;

    public event EventHandler? Updated;

    public Task StartAsync(CancellationToken ct = default)
    {
        if (_loopTask is not null) return Task.CompletedTask;
        SeedRetrospectiveSvt();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loopTask = Task.Run(() => StreamLoopAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public Task SetScenarioAsync(string scenario, CancellationToken ct = default)
    {
        _manualAlerts.Clear();
        Scenario = scenario;
        Guardrail.Reset();

        switch (scenario)
        {
            case "svt_episode":
                _baseHr = 148; _baseSpo2 = 97; _baseSqi = 0.95;
                break;
            case "hypertensive_bp":
                _baseHr = 84; _baseSpo2 = 98; _bpSys = 162; _bpDia = 96; _baseSqi = 0.96;
                break;
            case "critical_alarm":
                _baseHr = 172; _baseSpo2 = 94; _baseSqi = 0.94;
                break;
            case "motion_artifact":
                _baseHr = 185; _baseSpo2 = 97; _baseSqi = 0.30;
                break;
            default:
                Scenario = "normal";
                _baseHr = 72; _baseSpo2 = 98; _bpSys = 122; _bpDia = 78; _baseSqi = 0.97;
                break;
        }

        _hrBpm = _baseHr;
        _spo2Pct = _baseSpo2;
        _sqi = _baseSqi;
        Updated?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    private void UpdatePhysiologicalVariance(double tSec)
    {
        double respWave = Math.Sin(2.0 * Math.PI * tSec / 12.0);
        if (Scenario == "motion_artifact")
        {
            _hrBpm = _baseHr + Random.Shared.Next(-12, 13);
            _spo2Pct = Math.Clamp(_baseSpo2 + Random.Shared.Next(-2, 2), 92, 99);
            _sqi = Math.Round(Math.Clamp(_baseSqi + (Random.Shared.NextDouble() * 0.16 - 0.08), 0.15, 0.45), 2);
            return;
        }

        int hrDelta = (int)Math.Round(2.5 * respWave + (Random.Shared.NextDouble() * 2.0 - 1.0));
        int liveHr = Math.Max(30, _baseHr + hrDelta);
        if (Scenario == "critical_alarm") liveHr = Math.Max(168, liveHr);
        _hrBpm = liveHr;

        int spo2Delta = (respWave > 0.85 && Random.Shared.NextDouble() < 0.35) ? 1 : 0;
        _spo2Pct = Math.Min(100, _baseSpo2 + spo2Delta);
        _sqi = Math.Round(Math.Clamp(_baseSqi + 0.015 * respWave + (Random.Shared.NextDouble() * 0.02 - 0.01), 0.92, 0.99), 2);
    }

    private void SeedRetrospectiveSvt(double minutesAgo = 4.0, int durationSec = 45)
    {
        long nowUs = MonotonicClock.NowUs();
        long startUs = nowUs - (long)(minutesAgo * 60 * 1_000_000);
        long dtUs = (long)(1_000_000 / 130.0);
        int count = durationSec * 130;
        for (int i = 0; i < count; i++)
        {
            var (mv, _) = EcgSynthesizer.Synthesize(i / 130.0, 148, noisy: false);
            EcgBuffer.Append(startUs + i * dtUs, mv, 0.96);
        }
    }

    private async Task StreamLoopAsync(CancellationToken ct)
    {
        double dt = 1.0 / 130.0;
        double tSec = 0.0;
        int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            long tUs = MonotonicClock.NowUs();
            bool noisy = Scenario == "motion_artifact";
            var (mv, isRPeak) = EcgSynthesizer.Synthesize(tSec, _hrBpm, noisy);
            EcgBuffer.Append(tUs, mv, _sqi);

            if (isRPeak && !noisy) Guardrail.RecordRPeak(tUs);

            if (tick % 130 == 0)
            {
                UpdatePhysiologicalVariance(tSec);
                Spo2Buffer.Append(tUs, _spo2Pct, _sqi);
                Guardrail.Evaluate(tUs, _hrBpm, _spo2Pct, _sqi);
            }

            if (tick % 13 == 0) // ~10 Hz UI update
            {
                Updated?.Invoke(this, EventArgs.Empty);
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
        new PeripheralInfo("polar-h10", "Polar H10 ECG Strap", "BLE GATT 0x180D", 94, _sqi, true),
        new PeripheralInfo("omron-evolv", "Omron Evolv BP Cuff", "BLE GATT 0x1810", 88, 1.0, true),
        new PeripheralInfo("littmann-core", "Littmann CORE Stethoscope", "BLE GATT", 91, 0.96, true),
    };

    public Task<Dictionary<string, object>> TriggerReadingAsync(string deviceType, CancellationToken ct = default)
    {
        long tUs = MonotonicClock.NowUs();
        if (deviceType == "blood_pressure")
        {
            if (Scenario == "hypertensive_bp")
            {
                _bpSys = 162 + Random.Shared.Next(-2, 3);
                _bpDia = 96 + Random.Shared.Next(-2, 3);
            }
            else
            {
                _bpSys = 122 + Random.Shared.Next(-2, 3);
                _bpDia = 78 + Random.Shared.Next(-2, 3);
            }
            int map = (int)Math.Round(_bpDia + (_bpSys - _bpDia) / 3.0);
            Updated?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new Dictionary<string, object>
            {
                ["device"] = "Omron Evolv",
                ["BP_sys"] = _bpSys,
                ["BP_dia"] = _bpDia,
                ["MAP"] = map,
                ["t_mono_us"] = tUs
            });
        }

        string finding = Scenario == "normal"
            ? "S1/S2 heart sounds distinct; no systolic murmur detected"
            : "Grade II mid-systolic murmur detected on spectral envelope";

        return Task.FromResult(new Dictionary<string, object>
        {
            ["device"] = "Littmann CORE Digital Stethoscope",
            ["sample_rate_hz"] = 4000,
            ["finding"] = finding,
            ["t_mono_us"] = tUs
        });
    }

    public void AddManualAlert(DetailedClinicalAlert alert) => _manualAlerts.Add(alert);

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }
    }
}