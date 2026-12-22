using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Freeside.Infrastructure.Observability;

namespace Freeside.Infrastructure.Tests.Observability;

/// <summary>
/// Records what the Freeside.Payments meter emits while it's alive. The meter is static and other
/// tests run in parallel, so assertions look for a measurement with this test's own tags rather
/// than counting everything.
/// </summary>
internal sealed class MetricCapture : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<Measured> _measured = new();

    public MetricCapture()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == PaymentMetrics.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.Start();
    }

    public IReadOnlyList<Measured> All => [.. _measured];

    /// <summary>Reads the observable gauges now.</summary>
    public void Observe() => _listener.RecordObservableInstruments();

    public IReadOnlyList<Measured> Of(string name, params (string Key, string Value)[] tags) =>
        [.. _measured.Where(m => m.Name == name && tags.All(t => m.Tags.TryGetValue(t.Key, out var v) && v == t.Value))];

    public void Dispose() => _listener.Dispose();

    private void Add(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            copy[tag.Key] = tag.Value?.ToString() ?? "";
        }

        _measured.Enqueue(new Measured(instrument.Name, value, copy));
    }

    internal sealed record Measured(string Name, long Value, IReadOnlyDictionary<string, string> Tags);
}
