using System.Diagnostics;
using Serilog.Events;

namespace MCEPatcher.Blazor;

public enum WasmPatchStepState
{
    Running,
    Succeeded,
    Failed,
}

public readonly record struct WasmLogLine(
    string Text,
    LogEventLevel Level,
    DateTimeOffset Timestamp
)
{
    public bool IsError => Level >= LogEventLevel.Error;
    public bool IsWarning => Level is LogEventLevel.Warning;
    public bool IsVerbose => Level <= LogEventLevel.Debug;
}

public sealed class WasmPatchStep
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly List<WasmLogLine> _logs = [];

    public WasmPatchStep(string title)
    {
        Title = title;
    }

    public string Title { get; }
    public WasmPatchStepState State { get; private set; } = WasmPatchStepState.Running;
    public bool IsRunning => State is WasmPatchStepState.Running;
    public bool IsSucceeded => State is WasmPatchStepState.Succeeded;
    public bool IsFailed => State is WasmPatchStepState.Failed;

    public bool IsExpanded { get; set; } = true;

    public double? Progress { get; internal set; }
    public bool HasProgress => Progress is not null;
    public double ProgressPercent => (Progress ?? 0d) * 100d;

    public TimeSpan Elapsed => _stopwatch.Elapsed;
    public IReadOnlyList<WasmLogLine> Logs => _logs;
    public bool HasLogs => _logs.Count > 0;

    public string StatusText => State switch
    {
        WasmPatchStepState.Running when Progress is { } v => $"{v:P0}",
        WasmPatchStepState.Running => string.Empty,
        _ => FormatDuration(_stopwatch.Elapsed)
    };

    internal void AddLog(WasmLogLine line)
        => _logs.Add(line);

    internal void Complete(bool success)
    {
        if (State is not WasmPatchStepState.Running)
        {
            return;
        }

        _stopwatch.Stop();
        State = success ? WasmPatchStepState.Succeeded : WasmPatchStepState.Failed;
        IsExpanded = !success;
    }

    public string GetLogText()
        => string.Join('\n', _logs.Select(l => l.Text));

    private static string FormatDuration(TimeSpan elapsed)
    {
        var seconds = elapsed.TotalSeconds;
        return seconds < 60
            ? $"{seconds:0.0} s"
            : $"{(int)seconds / 60} min {(int)seconds % 60} s";
    }
}
