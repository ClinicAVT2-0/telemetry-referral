using System;
using System.Collections.Generic;

namespace ClinicAVT.App.Adapters.BDRE.Discovery;

internal sealed record BleDeviceCandidate(
    ulong BluetoothAddress,
    string LocalName,
    IReadOnlySet<Guid> AdvertisedServices,
    short Rssi,
    long LastSeenMs
);