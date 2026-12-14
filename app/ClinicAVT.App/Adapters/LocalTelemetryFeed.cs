using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClinicAVT.App.Core.Common;
using ClinicAVT.App.Core.Ports;
using ClinicAVT.App.Core.Telemetry;

namespace ClinicAVT.App.Adapters;

public sealed class LocalTelemetryFeed : ITelemetryFeed, IAsyncDisposable
{
    private readonly IDeviceEngine _engine;
    private readonly InProcessMcpTelemetryServer _mcpServer;
    private bool _started;

    public bool IsConnected => _engine.IsConnected;
    public string? LastError => _engine.LastError;
    public VitalsFrame? LatestVitals => _engine.GetLatestVitals();
    public IReadOnlyList<EcgPoint> RecentEcg => _engine.EcgBuffer.LatestN(260);

    public event EventHandler? Updated;

    public LocalTelemetryFeed(IDeviceEngine engine, InProcessMcpTelemetryServer mcpServer)
    {
        _engine = engine;
        _mcpServer = mcpServer;
        _engine.Updated += OnEngineUpdated;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started) return;
        _started = true;
        await _engine.StartAsync(cancellationToken);
        await _mcpServer.StartAsync(cancellationToken);
    }

    public Task SetScenarioAsync(string scenario, CancellationToken cancellationToken = default) =>
        _engine.SetScenarioAsync(scenario, cancellationToken);

    public async Task<string> TriggerReadingAsync(string deviceType, CancellationToken cancellationToken = default) =>
        JsonSerializer.Serialize(await _engine.TriggerReadingAsync(deviceType, cancellationToken));

    private void OnEngineUpdated(object? sender, EventArgs e) =>
        Updated?.Invoke(this, e);


    public ValueTask DisposeAsync()
    {
        _engine.Updated -= OnEngineUpdated;
        return ValueTask.CompletedTask;

        // await _mcpServer.DisposeAsync();
        // await _engine.DisposeAsync();
    }
}