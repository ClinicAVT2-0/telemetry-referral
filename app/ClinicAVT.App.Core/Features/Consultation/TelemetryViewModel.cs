using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using ClinicAVT.App.Core.Ports;

namespace ClinicAVT.App.Core.Features.Consultation;

public sealed class TelemetryViewModel : INotifyPropertyChanged
{
    private readonly ITelemetryFeed _feed;
    private readonly IUiDispatcher _dispatcher;

    private string _statusBadge = "BDRE offline";
    private string _hrDisplay = "-- bpm";
    private string _spo2Display = "-- %";
    private string _bpDisplay = "---/-- mmHg";
    private string _sqiDisplay = "SQI --";
    private string _ecgPointsData = "";
    private string _alertBannerText = "";
    private bool _hasAlert;
    private string _selectedScenario = "normal";

    public event PropertyChangedEventHandler? PropertyChanged;

    public TelemetryViewModel(ITelemetryFeed feed, IUiDispatcher dispatcher)
    {
        _feed = feed;
        _dispatcher = dispatcher;
        _feed.Updated += OnFeedUpdated;
        _ = _feed.StartAsync();
    }

    public IReadOnlyList<string> Scenarios { get; } = new[]
    {
        "normal",
        "svt_episode",
        "hypertensive_bp",
        "critical_alarm",
        "motion_artifact"
    };

    public string StatusBadge
    {
        get => _statusBadge;
        private set => SetField(ref _statusBadge, value);
    }

    public string HrDisplay
    {
        get => _hrDisplay;
        private set => SetField(ref _hrDisplay, value);
    }

    public string SpO2Display
    {
        get => _spo2Display;
        private set => SetField(ref _spo2Display, value);
    }

    public string BpDisplay
    {
        get => _bpDisplay;
        private set => SetField(ref _bpDisplay, value);
    }

    public string SqiDisplay
    {
        get => _sqiDisplay;
        private set => SetField(ref _sqiDisplay, value);
    }

    /// <summary>Space-separated "x,y" coordinates scaled for a 220x36 Polyline viewport.</summary>
    public string EcgPointsData
    {
        get => _ecgPointsData;
        private set => SetField(ref _ecgPointsData, value);
    }

    public bool HasAlert
    {
        get => _hasAlert;
        private set => SetField(ref _hasAlert, value);
    }

    public string AlertBannerText
    {
        get => _alertBannerText;
        private set => SetField(ref _alertBannerText, value);
    }

    public string SelectedScenario
    {
        get => _selectedScenario;
        set
        {
            if (value is string s && SetField(ref _selectedScenario, value))
            {
                _ = _feed.SetScenarioAsync(value);
            }
        }
    }

    public Task TriggerBpAsync() => _feed.TriggerReadingAsync("blood_pressure");

    private void OnFeedUpdated(object? sender, EventArgs e)
    {
        _dispatcher.Post(() =>
        {
            if (!_feed.IsConnected || _feed.LatestVitals is null)
            {
                StatusBadge = string.IsNullOrWhiteSpace(_feed.LastError)
                    ? "BDRE Offline"
                    : $"BDRE Error: {_feed.LastError}";
                return;
            }

            var v = _feed.LatestVitals;
            bool isLive = v.Scenario == "live_ble";

            StatusBadge = isLive
                ? (v.HrBpm > 0 ? "BLE • receiving" : "BLE • awaiting")
                : "BDRE Simulated";

            HrDisplay = v.HrBpm > 0
                ? $"{v.HrBpm} bpm"
                : "-- bpm";

            SpO2Display = v.SpO2Pct > 0
                ? $"{v.SpO2Pct}%"
                : "-- %";

            BpDisplay = v.BpSys > 0 && v.BpDia > 0
                ? $"{v.BpSys}/{v.BpDia}"
                : "---/--";

            SqiDisplay = v.HrBpm > 0
                ? $"SQI {v.Sqi:F2}"
                : "SQI --";

            if (v.Alerts.Count > 0)
            {
                HasAlert = true;
                AlertBannerText = $"CRITICAL: {v.Alerts[0].Condition}";
            }
            else
            {
                HasAlert = false;
                AlertBannerText = "";
            }

            EcgPointsData = isLive && v.HrBpm <= 0
            ? ""
            : BuildPolylinePoints(_feed.RecentEcg, width: 220, height: 36);
        });
    }

    private static string BuildPolylinePoints(IReadOnlyList<EcgPoint> samples, double width, double height)
    {
        if (samples.Count < 2) return "";
        // Map mV range [-0.5, +1.5] onto [height, 0]
        const double minMv = -0.5;
        const double spanMv = 2.0;
        double stepX = width / (samples.Count - 1);

        var coords = new string[samples.Count];
        for (int i = 0; i < samples.Count; i++)
        {
            double x = i * stepX;
            double norm = Math.Clamp((samples[i].Mv - minMv) / spanMv, 0.0, 1.0);
            double y = height * (1.0 - norm);
            coords[i] = FormattableString.Invariant($"{x:F1},{y:F1}");
        }
        return string.Join(' ', coords);
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}