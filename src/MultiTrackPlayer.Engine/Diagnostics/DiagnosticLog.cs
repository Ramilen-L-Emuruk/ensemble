using System.Diagnostics;

namespace MultiTrackPlayer.Engine.Diagnostics;

/// <summary>
/// セッション診断ログと、設定に関係なく記録する異常ログ。
/// 呼出元では有界キューへの投入だけを行い、専用スレッドがファイルを操作する。
/// </summary>
public static class DiagnosticLog
{
    private const int MaxLogFileCount = 10;
    private const string FileNamePattern = "session-*.log";
    private const string FatalFileName = "fatal.log";
    private const long MaxFatalFileBytes = 1024 * 1024;
    private const string FatalFileMutexName = @"Local\MultiTrackPlayer_FatalLog";
    private static readonly TimeSpan FatalFileLockTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FatalFileRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly object Gate = new();
    private static readonly HashSet<Session> Sessions = new();
    private static Session? _current;
    private static readonly DiagnosticLogQueue<Entry> Queue = new(Consume, RetireSessions);

    public static string DefaultDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiTrackPlayer", "logs");

    static DiagnosticLog()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { Disable(); Flush(TimeSpan.FromMilliseconds(500)); };
    }

    public static bool Enabled { get { lock (Gate) return _current != null; } }

    // WriterとFailedは専用スレッドのみが操作する。PendingとCurrentはGateで守る。
    private sealed class Session(string directory)
    {
        internal readonly string DirectoryPath = directory;
        internal readonly string FileName = $"session-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.log";
        internal StreamWriter? Writer;
        internal bool Failed;
        internal int Pending;
    }
    private sealed record Entry(Session? Session, string Line, bool Fatal, bool Internal = false);

    public static void Enable(string directory)
    {
        lock (Gate)
        {
            if (_current != null) return;
            var session = new Session(directory);
            if (!Post(session, "log", "診断ログ開始", false)) return;
            Sessions.Add(session);
            _current = session;
        }
    }

    public static void Disable()
    {
        lock (Gate)
        {
            if (_current == null) return;
            Post(_current, "log", "診断ログ終了", false);
            _current = null;
            Queue.Wake();
        }
    }

    /// <summary>終了・異常終了時のみ使用。I/O停止時は指定時間で諦める。</summary>
    public static bool Flush(TimeSpan timeout) => Queue.Flush(timeout);

    public static void Write(string category, string message)
    {
        lock (Gate)
        {
            if (_current != null) Post(_current, category, message, false);
        }
    }

    public static void WriteFatal(string category, string message)
    {
        lock (Gate) Post(_current, category, message, true);
    }

    /// <summary>全経路が専用スレッドへ投入するため、従来の呼出元との互換エイリアス。</summary>
    public static void WriteDeferred(string category, string message) => Write(category, message);
    /// <inheritdoc cref="WriteDeferred"/>
    public static void WriteFatalDeferred(string category, string message) => WriteFatal(category, message);

    // Gate内で打刻と投入を揃える。ファイルI/Oや完了待ちは一切行わない。
    private static bool Post(Session? session, string category, string message, bool fatal, bool internalNotice = false)
    {
        if (session != null) session.Pending++;
        bool accepted = Queue.TryWrite(new(session, FormatLine(category, message), fatal, internalNotice), fatal);
        if (!accepted && session != null) session.Pending--;
        return accepted;
    }

    private static string FormatLine(string category, string message) =>
        $"{DateTime.Now:HH:mm:ss.fff} [T{Environment.CurrentManagedThreadId,2}] [{category}] {message}";

    private static void Consume(Entry entry)
    {
        var timer = Stopwatch.StartNew();
        string started = DateTime.Now.ToString("HH:mm:ss.fff");
        try
        {
            WriteEntry(entry.Session, entry.Line, entry.Fatal);
            Queue.ReportDropped(dropped => PostNotice(entry.Session, "log-queue", $"混雑のためログを{dropped}件記録できなかった"));
            // 通知自身の遅延から通知を作り続けない。
            if (!entry.Internal && timer.ElapsedMilliseconds >= 250)
                PostNotice(entry.Session, "log-io",
                    $"ログI/Oが遅延 start={started} elapsedMs={timer.Elapsed.TotalMilliseconds:F1}（専用スレッド内）");
        }
        finally
        {
            lock (Gate) { if (entry.Session != null) entry.Session.Pending--; }
        }
    }

    private static bool PostNotice(Session? session, string category, string message)
    {
        lock (Gate) return Post(session, category, message, true, internalNotice: true);
    }

    private static void WriteEntry(Session? session, string line, bool fatal)
    {
        if (session != null && !session.Failed)
        {
            try
            {
                if (session.Writer == null)
                {
                    Directory.CreateDirectory(session.DirectoryPath);
                    DeleteOldLogs(session.DirectoryPath);
                    session.Writer = new StreamWriter(new FileStream(
                        Path.Combine(session.DirectoryPath, session.FileName), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                        { AutoFlush = true };
                }
                session.Writer.WriteLine(line);
                return;
            }
            catch
            {
                session.Failed = true;
                lock (Gate) { if (ReferenceEquals(_current, session)) _current = null; }
                try { session.Writer?.Dispose(); } catch { }
                session.Writer = null;
            }
        }
        if (fatal) AppendToFatalFile(line);
    }

    private static void RetireSessions()
    {
        Session[] retired;
        lock (Gate)
        {
            retired = Sessions.Where(s => !ReferenceEquals(s, _current) && s.Pending == 0).ToArray();
            foreach (var session in retired) Sessions.Remove(session);
        }
        // DisposeにもI/Oがあり得るためGateの外、専用スレッド上でのみ行う。
        foreach (var session in retired)
        {
            try { session.Writer?.Dispose(); } catch { }
            session.Writer = null;
        }
    }

    private static void DeleteOldLogs(string directory)
    {
        try
        {
            var files = Directory.GetFiles(directory, FileNamePattern).OrderBy(f => f).ToArray();
            for (int i = 0; i < files.Length - (MaxLogFileCount - 1); i++)
            {
                try { File.Delete(files[i]); } catch { }
            }
        }
        catch { }
    }
    private static void AppendToFatalFile(string line)
    {
        // 二重起動していると両プロセスから同時に追記されて片方が失われる。
        // ただし異常終了の処理を長く止めるわけにもいかないので、取れなければ諦めて書く
        Mutex? mutex = null;
        bool acquired = false;
        try
        {
            mutex = new Mutex(false, FatalFileMutexName);
            try { acquired = mutex.WaitOne(FatalFileLockTimeout); }
            catch (AbandonedMutexException) { acquired = true; } // 直前の保持プロセスが落ちた場合

            Directory.CreateDirectory(DefaultDirectory);
            string path = Path.Combine(DefaultDirectory, FatalFileName);
            if (File.Exists(path) && new FileInfo(path).Length > MaxFatalFileBytes)
                File.Delete(path);

            // ミューテックスを取れないまま書き込みが競合すると IOException になり、
            // セッションログにも書けていないこの行が完全に失われる。間を置いて 1 度だけ再試行する
            if (!TryAppendLine(path, line) && !acquired)
            {
                Thread.Sleep(FatalFileRetryDelay);
                TryAppendLine(path, line);
            }
        }
        catch
        {
            // ログが書けない環境でも、異常終了そのものの処理は妨げない
        }
        finally
        {
            if (acquired)
            {
                try { mutex!.ReleaseMutex(); }
                catch { /* 解放できなくても終了処理は続ける */ }
            }
            mutex?.Dispose();
        }
    }

    /// <returns>書き込めた場合 true。</returns>
    private static bool TryAppendLine(string path, string line)
    {
        try
        {
            File.AppendAllText(path, line + Environment.NewLine);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
