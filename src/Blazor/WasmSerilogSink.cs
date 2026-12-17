using MCEPatcher.Core;
using Serilog.Core;
using Serilog.Events;

namespace MCEPatcher.Blazor;

internal sealed class WasmSerilogSink : ILogEventSink
{
    public static event Action<WasmLogLine>? LogEmitted;

    public void Emit(LogEvent logEvent)
    {
        if (logEvent.Properties.ContainsKey(PatchProgress.StepMarkerProperty))
        {
            return;
        }

        var text = logEvent.RenderMessage();
        if (logEvent.Exception is not null)
        {
            text += Environment.NewLine + logEvent.Exception;
        }

        LogEmitted?.Invoke(new WasmLogLine(text.TrimEnd(), logEvent.Level, logEvent.Timestamp));
    }
}
