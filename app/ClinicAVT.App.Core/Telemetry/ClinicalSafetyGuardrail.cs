using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ClinicAVT.App.Core.Ports;

namespace ClinicAVT.App.Core.Telemetry;

public sealed record DetailedClinicalAlert(
    string Severity,
    string Condition,
    long TMonoUs,
    IReadOnlyDictionary<string, object> Evidence)
{
    public ClinicalAlertItem ToSummary() => new(Severity, Condition, TMonoUs);
}

public sealed class ClinicalSafetyGuardrail
{
    private const double MinSqi = 0.85;
    private const long PersistenceUs = 3_000_000;
    private const int HrHighBpm = 160;
    private const int HrLowBpm = 40;
    private const int Spo2LowPct = 88;
    private const long AsystoleLimitUs = 3_000_000;

    private readonly Lock _lock = new();
    private long? _hrBreachStartUs;
    private long? _spo2BreachStartUs;
    private long? _lastRPeakUs;
    private readonly Dictionary<string, DetailedClinicalAlert> _activeAlerts = new();

    public void Reset()
    {
        lock (_lock)
        {
            _hrBreachStartUs = null;
            _spo2BreachStartUs = null;
            _lastRPeakUs = null;
            _activeAlerts.Clear();
        }
    }

    public void RecordRPeak(long tMonoUs)
    {
        lock (_lock)
        {
            _lastRPeakUs = tMonoUs;
        }
    }

    public List<DetailedClinicalAlert> Evaluate(long tMonoUs, int hrBpm, int spo2Pct, double sqi)
    {
        lock (_lock)
        {
            if (sqi <= MinSqi)
            {
                _hrBreachStartUs = null;
                _spo2BreachStartUs = null;
                return _activeAlerts.Values.ToList();
            }

            if (hrBpm > 0 && (hrBpm > HrHighBpm || hrBpm < HrLowBpm))
            {
                if (_hrBreachStartUs is null)
                {
                    _hrBreachStartUs = tMonoUs;
                }
                else if ((tMonoUs - _hrBreachStartUs.Value) >= PersistenceUs)
                {
                    string label = hrBpm > HrHighBpm ? "Extreme Tachycardia" : "Severe Bradycardia";
                    _activeAlerts["hr"] = new DetailedClinicalAlert(
                        "CRITICAL",
                        $"{label} ({hrBpm} bpm)",
                        tMonoUs,
                        new Dictionary<string, object> { ["hr_bpm"] = hrBpm, ["sqi"] = Math.Round(sqi, 3) });
                }
            }
            else
            {
                _hrBreachStartUs = null;
                _activeAlerts.Remove("hr");
            }

            if (spo2Pct > 0 && spo2Pct < Spo2LowPct)
            {
                if (_spo2BreachStartUs is null)
                {
                    _spo2BreachStartUs = tMonoUs;
                }
                else if ((tMonoUs - _spo2BreachStartUs.Value) >= PersistenceUs)
                {
                    _activeAlerts["spo2"] = new DetailedClinicalAlert(
                        "CRITICAL",
                        $"Acute Hypoxemia (SpO2 {spo2Pct}%)",
                        tMonoUs,
                        new Dictionary<string, object> { ["spo2_pct"] = spo2Pct, ["sqi"] = Math.Round(sqi, 3) });
                }
            }
            else
            {
                _spo2BreachStartUs = null;
                _activeAlerts.Remove("spo2");
            }

            if (_lastRPeakUs is not null)
            {
                long pauseUs = tMonoUs - _lastRPeakUs.Value;
                if (pauseUs >= AsystoleLimitUs)
                {
                    _activeAlerts["asystole"] = new DetailedClinicalAlert(
                        "CRITICAL",
                        $"Asystolic Pause ({pauseUs / 1_000_000.0:F1}s)",
                        tMonoUs,
                        new Dictionary<string, object> { ["pause_ms"] = pauseUs / 1000, ["sqi"] = Math.Round(sqi, 3) });
                }
                else
                {
                    _activeAlerts.Remove("asystole");
                }
            }

            return _activeAlerts.Values.ToList();
        }
    }
}