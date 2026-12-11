namespace MultiTrackPlayer.Core.Models;

public sealed record AudioLevel(double ActiveRms, double Peak, int ActiveBlocks);

/// <summary>400msごとの平均エネルギーを蓄積し、無音を除いた中央値と標本ピークを求める。</summary>
public sealed class AudioLevelAccumulator
{
    private const int BlockSamples = 48000 * 2 * 2 / 5; // 48kHz stereo, 400ms
    private readonly List<double> _blocks = new();
    private double _sum, _peak;
    private int _count;

    public void Add(ReadOnlySpan<float> samples)
    {
        foreach (float sample in samples)
        {
            if (!float.IsFinite(sample)) throw new InvalidDataException("音声に無効なサンプルが含まれる");
            _peak = Math.Max(_peak, Math.Abs(sample));
            _sum += (double)sample * sample;
            if (++_count == BlockSamples) CompleteBlock();
        }
    }

    public void EndSegment()
    {
        if (_count >= 4800 * 2) CompleteBlock(); // 100ms未満の端数は代表値から除外する。
        _sum = 0; _count = 0;
    }

    private void CompleteBlock()
    {
        _blocks.Add(_sum / _count);
        _sum = 0; _count = 0;
    }

    public AudioLevel Measure()
    {
        var blocks = _blocks.Where(v => v >= 1e-6).Order().ToArray(); // 絶対ゲート -60dBFS
        if (blocks.Length == 0) return new(0, _peak, 0);
        double reference = blocks[(int)((blocks.Length - 1) * .9)];
        var active = blocks.Where(v => v >= reference / 100).ToArray(); // 相対ゲート -20dB
        return new(Math.Sqrt(active[active.Length / 2]), _peak, active.Length);
    }
}

public sealed record AudioBalanceTrack(int TrackNumber, AudioLevel Level, bool Audible, double CurrentPercent = 100);

/// <summary>代表RMS -24dBFSを目安とする一回限りの調整。意味的な声/BGM分類は行わない。</summary>
public static class AudioBalance
{
    public static IReadOnlyList<(double Start, double End)> SampleWindows(double duration)
    {
        if (!double.IsFinite(duration) || duration <= 0) return Array.Empty<(double, double)>();
        if (duration <= 48) return new[] { (0d, duration) };
        return Enumerable.Range(0, 8).Select(i =>
        {
            double start = (duration - 6) * i / 7;
            return (start, start + 6);
        }).ToArray();
    }

    public static IReadOnlyDictionary<int, double> Plan(IEnumerable<AudioBalanceTrack> tracks)
    {
        var all = tracks.ToArray();
        var valid = all.Where(t => t.Level.ActiveBlocks > 0 && t.Level.ActiveRms > 0 &&
            double.IsFinite(t.Level.ActiveRms) && double.IsFinite(t.Level.Peak) && t.Level.Peak > 0).ToArray();
        var gains = valid.ToDictionary(t => t.TrackNumber, t =>
            Math.Min(Math.Clamp(Math.Pow(10, -24d / 20) / t.Level.ActiveRms, .251188643, 3.981071706),
                Math.Pow(10, -3d / 20) / t.Level.Peak));
        double peakSum = valid.Where(t => t.Audible).Sum(t => t.Level.Peak * gains[t.TrackNumber]);
        // 代表音量が取れず％を維持するトラックにも、短いクリック等のピークがあり得る。
        double reserved = all.Where(t => t.Audible && !gains.ContainsKey(t.TrackNumber) &&
                double.IsFinite(t.Level.Peak) && t.Level.Peak > 0 && double.IsFinite(t.CurrentPercent))
            .Sum(t => t.Level.Peak * Math.Clamp(t.CurrentPercent, 0, AudioVolume.MaximumPercent) / 100);
        double remaining = Math.Max(0, Math.Pow(10, -1d / 20) - reserved);
        double common = peakSum > 0 ? Math.Min(1, remaining / peakSum) : 1;
        return valid.ToDictionary(t => t.TrackNumber, t => Math.Clamp(
            gains[t.TrackNumber] * (t.Audible ? common : 1) * 100, 0, AudioVolume.MaximumPercent));
    }
}
