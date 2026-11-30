namespace OrgExplorer.Persistence.Tests;

internal sealed class SaveClock : TimeProvider
{
    private long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref ticks);
    public void Advance(TimeSpan amount) => Interlocked.Add(ref ticks, amount.Ticks);
}
