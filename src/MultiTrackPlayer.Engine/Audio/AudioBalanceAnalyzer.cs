using System.Diagnostics;
using System.Runtime.InteropServices;
using MultiTrackPlayer.Core.Models;
using MultiTrackPlayer.Engine.Decoding;
using MultiTrackPlayer.Engine.Utilities;
using Sdcb.FFmpeg.Raw;
using static Sdcb.FFmpeg.Raw.ffmpeg;

namespace MultiTrackPlayer.Engine.Audio;

/// <summary>再生エンジンとは独立したコンテキストで音声だけを区間抽出する。呼出元がバックグラウンドへ渡す。</summary>
public static unsafe class AudioBalanceAnalyzer
{
    public static IReadOnlyDictionary<int, AudioLevel> Analyze(string path, IReadOnlyList<AudioTrackInfo> tracks,
        double duration, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        AVIOInterruptCB_callback interrupt = _ => token.IsCancellationRequested || timer.Elapsed.TotalSeconds > 60 ? 1 : 0;
        AVFormatContext* format = avformat_alloc_context();
        AVPacket* packet = null;
        AVFrame* frame = null;
        var decoders = new Dictionary<int, AudioDecoder>();
        var accumulators = tracks.ToDictionary(t => t.StreamIndex, _ => new AudioLevelAccumulator());
        try
        {
            Check();
            if (format == null) throw new OutOfMemoryException();
            format->interrupt_callback = new AVIOInterruptCB { callback = interrupt, opaque = null };
            Require(avformat_open_input(&format, path, null, null), "動画を開けない");
            Require(avformat_find_stream_info(format, null), "音声情報を取得できない");
            for (int i = 0; i < format->nb_streams; i++)
                format->streams[i]->discard = accumulators.ContainsKey(i) ? AVDiscard.Default : AVDiscard.All;
            foreach (var track in tracks)
                if (track.StreamIndex < 0 || track.StreamIndex >= format->nb_streams ||
                    format->streams[track.StreamIndex]->codecpar->codec_type != AVMediaType.Audio)
                    throw new IOException("動画の音声トラック構成が変わった");
            packet = av_packet_alloc(); frame = av_frame_alloc();
            if (packet == null || frame == null) throw new OutOfMemoryException();
            double origin = format->start_time == long.MinValue ? 0 : format->start_time / (double)AV_TIME_BASE;
            foreach (var window in AudioBalance.SampleWindows(duration))
            {
                Check();
                foreach (var decoder in decoders.Values) decoder.Dispose();
                decoders.Clear();
                long target = (long)((window.Start + origin) * AV_TIME_BASE);
                Require(avformat_seek_file(format, -1, long.MinValue, target, target, 0), "解析位置へ移動できない");
                foreach (var track in tracks) decoders.Add(track.StreamIndex, new AudioDecoder(format->streams[track.StreamIndex]));
                var done = new HashSet<int>();
                bool reachedEnd = false;
                for (int packets = 0; packets < 50000 && done.Count < tracks.Count; packets++)
                {
                    Check();
                    int read = av_read_frame(format, packet);
                    if (read == AVERROR_EOF)
                    {
                        foreach (var pair in decoders) { Require(pair.Value.SendPacket(null), "音声の末尾を読めない"); Drain(pair.Key); }
                        reachedEnd = true;
                        break;
                    }
                    Require(read, "音声の読み取りに失敗");
                    try
                    {
                        if (decoders.TryGetValue(packet->stream_index, out var decoder) && !done.Contains(packet->stream_index))
                        {
                            int send = decoder.SendPacket(packet);
                            if (send == -EAGAIN) { Drain(packet->stream_index); send = decoder.SendPacket(packet); }
                            Require(send, "音声をデコードできない");
                            Drain(packet->stream_index);
                        }
                    }
                    finally { av_packet_unref(packet); }
                    if (packets % 32 == 0) Thread.Sleep(1); // 本編再生とCPU/I/Oを奪い合い続けない。
                }
                if (!reachedEnd && done.Count < tracks.Count) throw new IOException("解析区間を読み終えられない");
                foreach (var accumulator in accumulators.Values) accumulator.EndSegment();

                void Drain(int index)
                {
                    var decoder = decoders[index];
                    while (true)
                    {
                        Check();
                        var outcome = decoder.TryReceiveFrame(frame);
                        if (outcome is ReceiveOutcome.Again or ReceiveOutcome.EndOfStream) break;
                        if (outcome == ReceiveOutcome.Error) throw new IOException("音声フレームの解析に失敗");
                        try
                        {
                            double pts = decoder.GetPtsSeconds(frame) - origin;
                            if (!double.IsFinite(pts)) throw new IOException("音声の時刻を取得できない");
                            if (pts >= window.End) { done.Add(index); continue; }
                            byte[] pcm = decoder.ResampleFrame(frame) ?? throw new IOException("解析用の音声変換に失敗");
                            var samples = MemoryMarshal.Cast<byte, float>(pcm.AsSpan());
                            int start = (int)Math.Clamp(Math.Ceiling((window.Start - pts) * 48000), 0, samples.Length / 2) * 2;
                            int end = (int)Math.Clamp(Math.Floor((window.End - pts) * 48000), 0, samples.Length / 2) * 2;
                            if (end > start) accumulators[index].Add(samples[start..end]);
                        }
                        finally { av_frame_unref(frame); }
                    }
                }
            }
            Check();
            return tracks.ToDictionary(t => t.TrackNumber, t => accumulators[t.StreamIndex].Measure());
        }
        finally
        {
            foreach (var decoder in decoders.Values) decoder.Dispose();
            if (frame != null) { var released = frame; av_frame_free(&released); }
            if (packet != null) av_packet_free(&packet);
            if (format != null) avformat_close_input(&format);
            GC.KeepAlive(interrupt);
        }

        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (timer.Elapsed.TotalSeconds > 60) throw new TimeoutException("音量解析が時間内に終わらなかった");
        }
        void Require(int result, string message)
        {
            Check();
            if (result < 0) throw new IOException($"{message}: {FFmpegError.Describe(result)}");
        }
    }
}
