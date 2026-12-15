using System;
using System.Collections.Generic;
using System.Linq;

namespace ClinicAVT.App.Adapters.BDRE.Discovery;

internal sealed class BleAdvertisementCache
{
    private readonly object _gate = new();

    private readonly Dictionary<ulong, BleDeviceCandidate> _devices = new();

    private readonly long _expiryMs;

    public BleAdvertisementCache(long expiryMs = 30_000)
    {
        _expiryMs = expiryMs;
    }

    public BleDeviceCandidate Observe(
        ulong address,
        string? localName,
        IEnumerable<Guid> advertisedServices,
        short rssi)
    {
        lock (_gate)
        {
            long nowMs = Environment.TickCount64;

            RemoveExpired(nowMs);

            _devices.TryGetValue(address, out var previous);

            string mergedName = !string.IsNullOrWhiteSpace(localName)
                ? localName
                : previous?.LocalName ?? string.Empty;

            var mergedServices = previous is not null
                ? new HashSet<Guid>(previous.AdvertisedServices)
                : new HashSet<Guid>();

            mergedServices.UnionWith(advertisedServices);

            var candidate = new BleDeviceCandidate(
                address,
                mergedName,
                mergedServices,
                rssi,
                nowMs
            );

            _devices[address] = candidate;

            return candidate;
        }
    }

    public IReadOnlyList<BleDeviceCandidate> GetSnapshot()
    {
        lock (_gate)
        {
            RemoveExpired(Environment.TickCount64);

            return _devices.Values.ToArray();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _devices.Clear();
        }
    }

    private void RemoveExpired(long nowMs)
    {
        var expiredAddresses = _devices
            .Where(entry => nowMs - entry.Value.LastSeenMs >= _expiryMs)
            .Select(entry => entry.Key)
            .ToArray();

        foreach (ulong address in expiredAddresses)
        {
            _devices.Remove(address);
        }
    }
}