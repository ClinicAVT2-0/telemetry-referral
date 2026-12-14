using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using ClinicAVT.App.Core.Ports;

namespace ClinicAVT.App.Core.Telemetry;

public static class MonotonicClock
{
    private static readonly long StartTimestamp = Stopwatch.GetTimestamp();

    public static long NowUs()
    {
        long elapsedTicks = Stopwatch.GetTimestamp() - StartTimestamp;
        return (long)(elapsedTicks * (1_000_000.0 / Stopwatch.Frequency));
    }
}

public sealed class CircularTelemetryBuffer
{
    private readonly EcgPoint[] _buffer;
    private readonly Lock _lock = new();
    private int _head;
    private int _count;

    public double SampleRateHz { get; }

    public CircularTelemetryBuffer(double sampleRateHz = 130.0, int retentionSeconds = 3600)
    {
        SampleRateHz = sampleRateHz;
        int capacity = Math.Max(1, (int)(sampleRateHz * retentionSeconds));
        _buffer = new EcgPoint[capacity];
    }

    public void Append(long tMonoUs, double value, double sqi = 1.0)
    {
        lock (_lock)
        {
            _buffer[_head] = new EcgPoint(tMonoUs, value, sqi);
            _head = (_head + 1) % _buffer.Length;
            if (_count < _buffer.Length) _count++;
        }
    }

    public List<EcgPoint> LatestN(int n)
    {
        lock (_lock)
        {
            int take = Math.Min(Math.Max(0, n), _count);
            var result = new List<EcgPoint>(take);
            int start = (_head - take + _buffer.Length) % _buffer.Length;
            for (int i = 0; i < take; i++)
            {
                result.Add(_buffer[(start + i) % _buffer.Length]);
            }
            return result;
        }
    }

    public List<EcgPoint> QueryWindow(long startTimeUs, int durationSeconds)
    {
        long endTimeUs = startTimeUs + (durationSeconds * 1_000_000L);
        lock (_lock)
        {
            var result = new List<EcgPoint>();
            int start = (_head - _count + _buffer.Length) % _buffer.Length;
            for (int i = 0; i < _count; i++)
            {
                var pt = _buffer[(start + i) % _buffer.Length];
                if (pt.TMonoUs >= startTimeUs && pt.TMonoUs <= endTimeUs)
                {
                    result.Add(pt);
                }
            }
            return result;
        }
    }
}