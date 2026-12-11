using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Audio;

namespace MultiTrackPlayer.Tests.Integration;

[Collection(ProcessWideStateCollection.Name)]
public sealed class AudioBalanceAnalyzerTests : IClassFixture<TestMediaFixture>
{
    private readonly TestMediaFixture _media;
    public AudioBalanceAnalyzerTests(TestMediaFixture media) => _media = media;
    private static AudioTrackInfo Track(int index, int number) => new(index, number, "test", "", "aac", 2, 48000);

    [Fact]
    public void SeparateContext_AnalyzesAllTracksAndCanBeReopened()
    {
        var tracks = Enumerable.Range(1, 3).Select(i => Track(i, i)).ToArray();
        var result = AudioBalanceAnalyzer.Analyze(_media.ThreeTracks, tracks, 3, CancellationToken.None);
        Assert.Equal(3, result.Count);
        Assert.All(result.Values, level =>
        {
            Assert.True(level.ActiveBlocks > 0);
            Assert.InRange(level.ActiveRms, .001, 1);
            Assert.True(level.Peak >= level.ActiveRms);
        });
        var again = AudioBalanceAnalyzer.Analyze(_media.ThreeTracks, tracks, 3, CancellationToken.None);
        Assert.Equal(result[1].ActiveRms, again[1].ActiveRms, 6);
    }

    [Fact]
    public void CancellationAndInvalidTrack_DoNotPreventNextAnalysis()
    {
        var tracks = new[] { Track(0, 1) };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => AudioBalanceAnalyzer.Analyze(_media.AudioOnly, tracks, 3, cancellation.Token));
        Assert.Throws<IOException>(() => AudioBalanceAnalyzer.Analyze(_media.AudioOnly, new[] { Track(50, 1) }, 3, CancellationToken.None));
        Assert.True(AudioBalanceAnalyzer.Analyze(_media.AudioOnly, tracks, 3, CancellationToken.None)[1].ActiveBlocks > 0);
    }

    [Fact]
    public void LongFile_SamplesMultipleWindows()
    {
        // WAVをその場で生成し、シークを含む長尺側の経路も通す。
        string path = Path.Combine(Path.GetTempPath(), "ensemble-balance-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            const int rate = 48000, seconds = 50;
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write("RIFF"u8.ToArray()); writer.Write(36 + rate * seconds * 2);
                writer.Write("WAVEfmt "u8.ToArray()); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
                writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
                writer.Write("data"u8.ToArray()); writer.Write(rate * seconds * 2);
                for (int i = 0; i < rate * seconds; i++) writer.Write((short)(3000 * Math.Sin(2 * Math.PI * 440 * i / rate)));
            }
            var level = AudioBalanceAnalyzer.Analyze(path, new[] { Track(0, 1) }, seconds, CancellationToken.None)[1];
            // 正弦波RMSとmono→stereoの各chへの配分で、それぞれ1/sqrt(2)となる。
            double expected = 3000d / 32768 / 2;
            Assert.InRange(level.ActiveRms, expected - .001, expected + .001);
            Assert.True(level.ActiveBlocks >= 100);
        }
        finally { File.Delete(path); }
    }
}
