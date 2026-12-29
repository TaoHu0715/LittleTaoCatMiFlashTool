namespace RomExtractor.Services;

/// <summary>
/// 把短间隔的累计字节快照换算成平滑速度（字节/秒）。
/// 使用一段固定长度的字节窗口，避免 0.5 秒瞬时差分随分段完成/重连大幅跳动。
/// </summary>
public sealed class TransferRateMeter
{
    private readonly Queue<(double Time, long Bytes)> _samples = new();
    private readonly double _windowSeconds;

    public TransferRateMeter(double windowSeconds = 1.5)
    {
        if (double.IsNaN(windowSeconds) || double.IsInfinity(windowSeconds) || windowSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(windowSeconds));
        _windowSeconds = windowSeconds;
    }

    public double Update(double nowSeconds, long totalBytes)
    {
        if (_samples.Count > 0 && nowSeconds < _samples.Last().Time)
        {
            _samples.Clear();
        }

        _samples.Enqueue((nowSeconds, totalBytes));
        // Keep crossing the window boundary by one sample so the computed rate
        // stays near a full 1.5s window instead of dropping to the last 0.5s.
        while (_samples.Count > 1 && nowSeconds - _samples.Peek().Time > _windowSeconds)
        {
            _samples.Dequeue();
        }

        var baseline = _samples.Peek();
        var elapsed = nowSeconds - baseline.Time;
        if (elapsed <= 0 || totalBytes < baseline.Bytes) return 0;
        return (totalBytes - baseline.Bytes) / elapsed;
    }

    public void Reset() => _samples.Clear();
}
