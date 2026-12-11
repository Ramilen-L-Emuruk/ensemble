using MultiTrackPlayer.Engine.Diagnostics;

namespace MultiTrackPlayer.Tests.Diagnostics;

/// <remarks>
/// <b><see cref="DiagnosticLog"/> はプロセス全体で 1 つの静的な状態。</b> このクラスは
/// <see cref="DiagnosticLog.Enable"/> で書き込み先を差し替えるため、同じ状態に依存する
/// テストクラスと**並列に走らせてはいけない**（理由と対象は
/// <see cref="ProcessWideStateCollection"/>）。
/// </remarks>
[Collection(ProcessWideStateCollection.Name)]
public sealed class DiagnosticLogTests : IDisposable
{
    private readonly string _directory;

    public DiagnosticLogTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "MultiTrackPlayerTests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        DiagnosticLog.Disable();
        DiagnosticLog.Flush(TimeSpan.FromSeconds(5));
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void OverflowNotice_KeepsTimestampOrderIncludingInternalMessages()
    {
        DiagnosticLog.Enable(_directory);
        string payload = new('x', 2048);
        Parallel.For(0, 20_000, _ => DiagnosticLog.Write("burst", payload));
        DiagnosticLog.Disable();
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(10)));
        var lines = File.ReadAllLines(Assert.Single(Directory.GetFiles(_directory, "session-*.log")));
        Assert.Contains(lines, line => line.Contains("[log-queue]"));
        var previous = TimeSpan.MinValue;
        foreach (string line in lines)
        {
            Assert.True(TimeSpan.TryParse(line[..12], out var stamp));
            Assert.True(stamp >= previous, $"timestamp reversed: {line[..Math.Min(line.Length, 100)]}");
            previous = stamp;
        }
    }

    [Fact]
    public void UnwritableSession_DoesNotPreventEnablingAnotherSession()
    {
        Directory.CreateDirectory(_directory);
        string invalid = Path.Combine(_directory, "file-not-folder");
        File.WriteAllText(invalid, "not a directory");
        DiagnosticLog.Enable(invalid);
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(5)));
        Assert.False(DiagnosticLog.Enabled);
        string valid = Path.Combine(_directory, "valid");
        DiagnosticLog.Enable(valid);
        DiagnosticLog.Write("recovered", "available");
        DiagnosticLog.Disable();
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(5)));
        Assert.Contains("[recovered] available", File.ReadAllText(Assert.Single(Directory.GetFiles(valid, "session-*.log"))));
    }

    [Fact]
    public void RapidSessionSwitch_DoesNotSendOldRecordsToNewFile()
    {
        string second = Path.Combine(_directory, "second");
        DiagnosticLog.Enable(_directory);
        DiagnosticLog.Write("switch", "first-session-only");
        DiagnosticLog.Disable();
        DiagnosticLog.Enable(second);
        DiagnosticLog.Write("switch", "second-session-only");
        DiagnosticLog.Disable();
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(5)));
        string firstLog = File.ReadAllText(Assert.Single(Directory.GetFiles(_directory, "session-*.log")));
        string secondLog = File.ReadAllText(Assert.Single(Directory.GetFiles(second, "session-*.log")));
        Assert.Contains("first-session-only", firstLog);
        Assert.DoesNotContain("second-session-only", firstLog);
        Assert.Contains("second-session-only", secondLog);
        Assert.DoesNotContain("first-session-only", secondLog);
    }

    [Fact]
    public void Enable_DeletesOldestFiles_WhenExistingLogsExceedLimit()
    {
        Directory.CreateDirectory(_directory);
        // ファイル名が時系列順にソートされる前提で、あらかじめ15件の古いログを用意する
        for (int i = 0; i < 15; i++)
        {
            string name = $"session-20260101-{i:D2}0000.log";
            File.WriteAllText(Path.Combine(_directory, name), "dummy");
        }

        DiagnosticLog.Enable(_directory);
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(5)));

        string[] files = Directory.GetFiles(_directory, "session-*.log");
        Assert.True(files.Length <= 10, $"expected at most 10 files, but found {files.Length}");

        // 最も新しかった既存ログ (index 14) は削除されずに残っているはず
        Assert.Contains(files, f => f.Contains("session-20260101-140000.log"));
        // 最も古かった既存ログ (index 0) は削除されているはず
        Assert.DoesNotContain(files, f => f.Contains("session-20260101-000000.log"));
    }

    /// <summary>
    /// <b>打刻の順序とファイル上の行順が食い違わないことの回帰テスト。</b>
    /// キューへの投入と<c>FormatLine</c>を同じ短いロック内で行う。外へ出すと
    /// 「打刻した順」と「書いた順」が入れ替わり、事象の順序を突き合わせる用途で
    /// <b>タイムスタンプが信用できなくなる</b>。通常・委譲経路とも同じFIFOへ投入する。
    /// </summary>
    /// <remarks>
    /// <b>偽陽性は出ない。</b> ロック内で打刻していれば逆転は原理的に起きない。
    /// 逆に窓を踏み外せば見逃す（打刻はミリ秒精度なので、境界を跨いだ瞬間だけが検出の機会）。
    /// <b>通ったことは保証ではなく反証の不在。</b>
    /// キュー容量内で同時投入し、欠落なしで書き出された行を照合する。
    /// </remarks>
    [Fact(DisplayName = "同時に書いても、行のタイムスタンプはファイル上で逆転しない")]
    public async Task Write_ConcurrentCallers_KeepsTimestampsInFileOrder()
    {
        const int linesPerThread = 512;

        Directory.CreateDirectory(_directory);
        DiagnosticLog.Enable(_directory);

        void Hammer(string category)
        {
            for (int i = 0; i < linesPerThread; i++) DiagnosticLog.Write(category, $"line {i}");
        }

        var other = Task.Run(() => Hammer("b"));
        Hammer("a");
        await other;

        // 閉じてから読む（書き込みが確定する）
        DiagnosticLog.Disable();
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(5)));

        string logPath = Assert.Single(Directory.GetFiles(_directory, "session-*.log"));
        string[] lines = File.ReadAllLines(logPath);

        // このテストが書いた行だけを見る。除外するものが2種類ある。
        // ①Enable / Disable が自分で書く「診断ログ開始」「診断ログ終了」
        // ②**他のテストクラスが書いた行。** DiagnosticLog は静的なグローバル状態で、
        //   実行中に別の検出器からログが届くことがあるため、件数の検証から除く。
        var previous = TimeSpan.MinValue;
        int checkedLines = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].Contains("[a] line ") && !lines[i].Contains("[b] line ")) continue;
            Assert.True(TimeSpan.TryParse(lines[i][..12], out var stamp), $"行 {i} の打刻が読めない: {lines[i]}");
            Assert.True(stamp >= previous,
                $"行 {i} で打刻が逆転した（前 {previous} → 今 {stamp}）: {lines[i]}");
            previous = stamp;
            checkedLines++;
        }

        // 書いた分がすべて残っていること（＝上のループが空回りしていないこと）を確かめる
        Assert.Equal(linesPerThread * 2, checkedLines);
    }
}
