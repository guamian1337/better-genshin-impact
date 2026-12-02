using System.Diagnostics;

namespace Fischless.GameCapture;

public static class CaptureLogger
{
    public static Action<string>? LogHandler { get; set; }

    public static void Log(string message)
    {
        Trace.WriteLine(message);
        LogHandler?.Invoke(message);
    }
}
