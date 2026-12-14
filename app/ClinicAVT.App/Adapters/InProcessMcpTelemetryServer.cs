using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClinicAVT.App.Core.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol.Types;
using ModelContextProtocol.Server;

namespace ClinicAVT.App.Adapters;

public sealed class InProcessMcpTelemetryServer : IAsyncDisposable
{
    private readonly IDeviceEngine _engine;
    private WebApplication? _webApp;

    public InProcessMcpTelemetryServer(IDeviceEngine engine) => _engine = engine;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_webApp is not null) return;

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:8765");
        builder.Services.AddSingleton(_engine);
        builder.Services
            .AddMcpServer(options => options.ServerInfo = new() { Name = "ClinicAVT-BDRE", Version = "2.0.0" })
            .WithHttpTransport()
            .WithTools<BdreMcpTools>()
            .WithListResourcesHandler((ctx, token) =>
            {
                var result = new ListResourcesResult
                {
                    Resources =
                    [
                        new Resource { Uri = "medical://devices/registry", Name = "Device Registry", MimeType = "application/json" },
                        new Resource { Uri = "medical://telemetry/vitals/latest", Name = "Latest Vitals", MimeType = "application/json" },
                        new Resource { Uri = "medical://telemetry/cardiac/stream", Name = "Cardiac Stream", MimeType = "application/json" }
                    ]
                };
                return ValueTask.FromResult(result);
            })
            .WithReadResourceHandler((ctx, token) =>
            {
                string uri = ctx.Params?.Uri ?? "";
                string json = uri switch
                {
                    "medical://devices/registry" => SerializeRegistry(_engine),
                    "medical://telemetry/vitals/latest" => SerializeLatestVitals(_engine),
                    "medical://telemetry/cardiac/stream" => SerializeCardiacStream(_engine),
                    _ => throw new InvalidOperationException($"Unknown resource URI: {uri}")
                };

                var result = new ReadResourceResult
                {
                    Contents =
                    [
                        new TextResourceContents
                        {
                            Uri = uri,
                            MimeType = "application/json",
                            Text = json
                        }
                    ]
                };
                return ValueTask.FromResult(result);
            });

        _webApp = builder.Build();
        _webApp.MapMcp("/mcp");
        await _webApp.StartAsync(ct);
    }

    private static string SerializeRegistry(IDeviceEngine engine)
    {
        var items = engine.GetRegistry().Select(d => new
        {
            device_id = d.DeviceId,
            name = d.Name,
            protocol = d.Protocol,
            battery_pct = d.BatteryPct,
            sqi = d.Sqi,
            connected = d.Connected
        });
        return JsonSerializer.Serialize(items);
    }

    private static string SerializeLatestVitals(IDeviceEngine engine)
    {
        var v = engine.GetLatestVitals();
        var payload = new
        {
            t_mono_us = v.TMonoUs,
            scenario = v.Scenario,
            HR = v.HrBpm,
            SpO2 = v.SpO2Pct,
            BP_sys = v.BpSys,
            BP_dia = v.BpDia,
            SQI = v.Sqi,
            alerts = v.Alerts.Select(a => new
            {
                severity = a.Severity,
                condition = a.Condition,
                t_mono_us = a.TMonoUs
            })
        };
        return JsonSerializer.Serialize(payload);
    }

    private static string SerializeCardiacStream(IDeviceEngine engine)
    {
        var samples = engine.EcgBuffer.LatestN(260).Select(s => new
        {
            t_mono_us = s.TMonoUs,
            mv = s.Mv,
            sqi = s.Sqi
        });
        return JsonSerializer.Serialize(new { sample_rate_hz = 130, samples });
    }

    public async ValueTask DisposeAsync()
    {
        if (_webApp is not null)
        {
            await _webApp.StopAsync();
            await _webApp.DisposeAsync();
            _webApp = null;
        }
    }
}

[McpServerToolType]
public sealed class BdreMcpTools(IDeviceEngine engine)
{
    [McpServerTool(Name = "trigger_device_reading"), Description("Commands a peripheral (Omron Evolv cuff or Littmann CORE stethoscope) to capture a reading.")]
    public async Task<string> TriggerDeviceReading(string deviceType, CancellationToken ct) =>
        JsonSerializer.Serialize(await engine.TriggerReadingAsync(deviceType, ct));

    [McpServerTool(Name = "query_telemetry_window"), Description("Fetches a historical slice from the circular ring buffer.")]
    public string QueryTelemetryWindow(string metric, long startTime, int duration)
    {
        var buf = metric == "spo2" ? engine.Spo2Buffer : engine.EcgBuffer;
        var samples = buf.QueryWindow(startTime, duration).Select(s => new
        {
            t_mono_us = s.TMonoUs,
            mv = s.Mv,
            sqi = s.Sqi
        });
        return JsonSerializer.Serialize(new
        {
            metric,
            start_time_us = startTime,
            duration_s = duration,
            count = samples.Count(),
            samples
        });
    }

    [McpServerTool(Name = "dispatch_clinical_alert"), Description("Triggers visual/auditory alarms on the WinUI 3 UI and queues referral context.")]
    public string DispatchClinicalAlert(string severity, string condition, Dictionary<string, object> evidence)
    {
        var alert = new DetailedClinicalAlert(severity, condition, MonotonicClock.NowUs(), evidence);
        engine.AddManualAlert(alert);
        return JsonSerializer.Serialize(new
        {
            dispatched = true,
            alert = new { severity = alert.Severity, condition = alert.Condition, t_mono_us = alert.TMonoUs, evidence = alert.Evidence }
        });
    }

    [McpServerTool(Name = "set_clinical_scenario"), Description("Switches the simulated patient telemetry stream for client walkthrough demonstrations.")]
    public async Task<string> SetClinicalScenario(string scenario, CancellationToken ct)
    {
        await engine.SetScenarioAsync(scenario, ct);
        return JsonSerializer.Serialize(new
        {
            status = "updated",
            active_scenario = engine.Scenario,
            t_mono_us = MonotonicClock.NowUs()
        });
    }
}