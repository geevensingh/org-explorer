using System.IO;

namespace Reading175;

internal sealed record ProbeSession(PrimitiveCollector? Producer, int OpenFaultType, int OpenHResult, bool ReportFailed)
{
    internal static ProbeSession Open(string path, Action<int, int> report, Guid sessionTag = default)
    {
        try { return new(new PrimitiveCollector(path, sessionTag: sessionTag), 0, 0, false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            var type = error is IOException ? 1 : error is UnauthorizedAccessException ? 2 : 3;
            var failed = false;
            try { report(type, error.HResult); }
            catch (Exception fallback) when (fallback is IOException or UnauthorizedAccessException or NotSupportedException or ObjectDisposedException)
            { failed = true; }
            return new(null, type, error.HResult, failed);
        }
    }
}

internal static class ProbeCall
{
    internal static T Run<T>(PrimitiveCollector? producer, int site, Func<T> action)
    {
        using var scope = producer?.Enter(site);
        try
        {
            var result = action();
            scope?.Returned(result is not null, result is bool boolean ? boolean : null);
            return result;
        }
        catch (Exception error) { scope?.Fault(error.HResult); throw; }
    }

    internal static void Run(PrimitiveCollector? producer, int site, Action action)
    {
        using var scope = producer?.Enter(site);
        try { action(); scope?.ReturnedVoid(); }
        catch (Exception error) { scope?.Fault(error.HResult); throw; }
    }
}

internal static class ReadingProbe
{
    private static PrimitiveCollector? producer;
    private static bool enabled;
    internal static ProbeSession? Session { get; private set; }

    internal static void Enable()
    {
        if (enabled) throw new InvalidOperationException("Only one reading collection is permitted.");
        enabled = true;
        var path = Environment.GetEnvironmentVariable("READING175_TRANSPORT")
            ?? throw new InvalidOperationException("Diagnostic transport must be explicitly owned.");
        var tag = Guid.ParseExact(Environment.GetEnvironmentVariable("READING175_SESSION_TAG")
            ?? throw new InvalidOperationException("The diagnostic session tag is unavailable."), "N");
        Session = ProbeSession.Open(path, (type, hResult) =>
            Console.Error.WriteLine($"READING175_TRANSPORT_OPEN_FAULT type={type} hResult={hResult} collectionComplete=false"), tag);
        producer = Session.Producer;
    }

    internal static PrimitiveCollector.Scope? Enter(int site) => producer?.Enter(site);
    internal static T Call<T>(int site, Func<T> action) => ProbeCall.Run(producer, site, action);
    internal static void Call(int site, Action action) => ProbeCall.Run(producer, site, action);
    internal static bool Guard(int site, bool value) => producer?.Guard(site, value) ?? value;
    internal static int ProductId(int value) => producer?.ProductId(value) ?? value;
}
