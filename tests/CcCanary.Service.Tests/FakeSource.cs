using CcCanary.Core.Attribution;

namespace CcCanary.Service.Tests;

/// <summary>A source of the history that the test feeds by hand (the real one is ETW and needs SYSTEM).</summary>
internal sealed class FakeSource : IAttributionSource
{
    public bool ThrowOnStart { get; init; }
    public bool Started { get; private set; }
    public bool Stopped { get; private set; }
    /// <summary>N4 fix 2: set by a test to say the reader of the history has ended (the engine then treats the owner as not known).</summary>
    public string? EndedWhyValue { get; set; }
    /// <summary>When set, asked every time the engine asks (a test flips the answer between two asks, or throws).</summary>
    public Func<string?>? EndedWhyFunc { get; set; }
    public string? EndedWhy => EndedWhyFunc is { } f ? f() : EndedWhyValue;
    public CcCanary.Core.Watch.IPermissionCheck? PermissionCheck { get; set; }
    public event Action<ProcessBirth>? Born;
    public event Action<ProcessDeath>? Died;
    public event Action<FileOpen>? Opened;
    public event Action<LostInterval>? Lost;
    public event Action<string>? Problem;
    public void Start() { if (ThrowOnStart) throw new InvalidOperationException("administrator required (fake)"); Started = true; }
    public void Stop() => Stopped = true;
    public void Emit(ProcessBirth b) => Born?.Invoke(b);
    public void Emit(ProcessDeath d) => Died?.Invoke(d);
    public void Emit(FileOpen o) => Opened?.Invoke(o);
    public void Emit(LostInterval l) => Lost?.Invoke(l);
    public void EmitProblem(string m) => Problem?.Invoke(m);
    /// <summary>B51: when set, the clock this source stamps its events with (a ring's Stopwatch tick -> a time). Null = no clock of its own (the default).</summary>
    public Func<long, DateTimeOffset?>? AttributionTimeFunc { get; set; }
    public DateTimeOffset? AttributionTimeOf(long stopwatchTicks) => AttributionTimeFunc?.Invoke(stopwatchTicks);
    public void Dispose() { }
}
