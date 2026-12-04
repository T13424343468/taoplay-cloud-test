using Android.Media;
using PlatformLog = TaoPlay.Platform.PlatformLog;

namespace TaoPlay.Platform.Android;

/// <summary>
/// 音频播放站（设计书路线B内核的节奏源）：独立提取器解音频轨 → MediaCodec 硬解 PCM → AudioTrack 出声。
/// 音轨时钟驱动播放节奏：视频帧按音频播放位置对齐出帧；无音轨的片源由内核用系统时钟兜底。
/// 倍速走 AudioTrack PlaybackParams（tempo 口径，不变调；真机验收注明）。
/// </summary>
public sealed class AudioPlaybackStation : IDisposable
{
    private MediaExtractor? _extractor;
    private MediaCodec? _codec;
    private AudioTrack? _track;
    private Thread? _pumpThread;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();

    private int _trackIndex = -1;
    private int _sampleRate;
    private int _channels;
    private Encoding _encoding = Encoding.Pcm16bit;
    private long _basePtsUs;          // 本轮起播的第一个采样 PTS
    private bool _basePtsSet;
    private volatile bool _eosIn;
    private volatile bool _eosOut;
    private volatile bool _paused;
    private float _speed = 1f;
    private long _seekTargetUs = -1;  // 待执行的 seek（微秒）
    private bool _disposed;
    private AudioFocusRequestClass? _focusRequest;   // API 26+ 音频焦点
    private NoOpFocusListener? _focusListener;  // 旧接口音频焦点

    /// <summary>文件里的音频轨数量（供界面音轨切换）。</summary>
    public int AudioTrackCount { get; private set; }

    /// <summary>音频轨容器时长（微秒；容器未标为 0）。</summary>
    public long DurationUs { get; private set; }

    /// <summary>当前使用的音频轨索引（未选中为 -1）。</summary>
    public int SelectedTrack => _trackIndex;

    /// <summary>音频是否在出声。</summary>
    public bool IsPlaying { get; private set; }

    /// <summary>音频已播完（EOS 进+出都到齐）。</summary>
    public bool Finished => _eosIn && _eosOut;

    /// <summary>当前播放位置（微秒，按 AudioTrack 播放头推算；未起播为 0）。</summary>
    public long CurrentPtsUs
    {
        get
        {
            lock (_lock)
            {
                if (!_basePtsSet || _sampleRate <= 0) return _basePtsSet ? _basePtsUs : 0;
                long head = 0;
                try { head = _track?.PlaybackHeadPosition ?? 0; } catch (Exception ex) { PlatformLog.W($"音频播放头读取失败: {ex.GetType().Name} {ex.Message}"); }
                var playedUs = head * 1_000_000L / _sampleRate;
                return _basePtsUs + playedUs;
            }
        }
    }

    /// <summary>
    /// 打开音频轨（独立提取器）。返回 true=有可用音频轨并就绪；false=无音轨或打开失败（内核走无声路径）。
    /// preferredTrackIndex 非空时选该轨（音轨切换），越界/失败回退第一轨。
    /// </summary>
    public bool TryOpen(string path, int? preferredTrackIndex = null)
    {
        try
        {
            _extractor = new MediaExtractor();
            _extractor.SetDataSource(path);
            int audioCount = 0;
            int firstAudio = -1;
            MediaFormat? format = null;
            for (int i = 0; i < _extractor.TrackCount; i++)
            {
                var f = _extractor.GetTrackFormat(i);
                var mime = f.GetString(MediaFormat.KeyMime) ?? "";
                if (!mime.StartsWith("audio/")) continue;
                audioCount++;
                if (firstAudio < 0) { firstAudio = i; format = f; }
            }
            AudioTrackCount = audioCount;
            if (firstAudio < 0 || format is null) return false;

            int chosen = firstAudio;
            if (preferredTrackIndex is int want && want >= 0 && want != firstAudio)
            {
                var wf = _extractor.GetTrackFormat(want);
                if (wf != null && (wf.GetString(MediaFormat.KeyMime) ?? "").StartsWith("audio/"))
                {
                    chosen = want;
                    format = wf;
                }
            }
            _trackIndex = chosen;
            _extractor.SelectTrack(chosen);
            if (format.ContainsKey(MediaFormat.KeyDuration))
                DurationUs = format.GetLong(MediaFormat.KeyDuration);

            var name = FindDecoder(format.GetString(MediaFormat.KeyMime)!);
            if (name is null) return false;
            _codec = MediaCodec.CreateByCodecName(name);
            _codec.Configure(format, null, null, MediaCodecConfigFlags.None);
            _codec.Start();

            _pumpThread = new Thread(PumpLoop) { IsBackground = true, Name = "TaoPlay-Audio" };
            _pumpThread.Start();
            return true;
        }
        catch (Exception ex)
        {
            PlatformLog.W($"音频站打开失败({Path.GetFileName(path)}): {ex.GetType().Name} {ex.Message}");
            Dispose();
            return false;
        }
    }

    private static string? FindDecoder(string mime)
    {
        foreach (var info in new MediaCodecList(MediaCodecListKind.RegularCodecs).GetCodecInfos() ?? Array.Empty<MediaCodecInfo>())
        {
            if (!info.IsEncoder && info.GetSupportedTypes().Contains(mime, StringComparer.OrdinalIgnoreCase))
                return info.Name;
        }
        return null;
    }

    /// <summary>泵线程：喂输入 → 收 PCM → 写 AudioTrack。输出格式就绪时建 AudioTrack 并起播。</summary>
    private void PumpLoop()
    {
        var info = new MediaCodec.BufferInfo();
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (_seekTargetUs >= 0)
                {
                    DoSeek(_seekTargetUs);
                    _seekTargetUs = -1;
                }
                if (_paused)
                {
                    Thread.Sleep(20);
                    continue;
                }

                // 喂输入
                if (!_eosIn && _codec is not null)
                {
                    var inId = _codec.DequeueInputBuffer(10000);
                    if (inId >= 0)
                    {
                        var inBuf = _codec.GetInputBuffer(inId)!;
                        var size = _extractor!.ReadSampleData(inBuf, 0);
                        if (size < 0)
                        {
                            _codec.QueueInputBuffer(inId, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                            _eosIn = true;
                        }
                        else
                        {
                            _codec.QueueInputBuffer(inId, 0, size, _extractor.SampleTime, MediaCodecBufferFlags.None);
                            _extractor.Advance();   // 读走一个样本必须推进, 否则永远重复同一个样本
                        }
                    }
                }

                // 收输出
                if (_codec is null) break;
                var outId = _codec.DequeueOutputBuffer(info, 10000);
                if (outId == (int)MediaCodecInfoState.OutputFormatChanged) continue;   // 输出格式就绪/变化: 收帧时 EnsureTrack 按新格式建轨
                if (outId == (int)MediaCodecInfoState.OutputBuffersChanged) continue;
                if (outId < 0) continue;
                if ((info.Flags & MediaCodecBufferFlags.CodecConfig) != 0)
                {
                    _codec.ReleaseOutputBuffer(outId, false);
                    continue;
                }
                if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0)
                {
                    _codec.ReleaseOutputBuffer(outId, false);
                    _eosOut = true;
                    break;
                }

                if (info.Size > 0)
                {
                    var outBuf = _codec.GetOutputBuffer(outId);
                    if (outBuf is not null)
                    {
                        EnsureTrack();
                        if (_track is not null)
                        {
                            outBuf.Position(info.Offset);
                            outBuf.Limit(info.Offset + info.Size);
                            if (!_basePtsSet)
                            {
                                _basePtsUs = info.PresentationTimeUs;
                                _basePtsSet = true;
                            }
                            var written = _track.Write(outBuf, info.Size, WriteMode.Blocking);
                            if (written < 0) PlatformLog.W($"音频写入失败: {written}");
                        }
                    }
                }
                _codec.ReleaseOutputBuffer(outId, false);
            }
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested)
                PlatformLog.W($"音频泵线程退出: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>输出格式就绪后建 AudioTrack（16bit/浮点按解码器给的口径）。</summary>
    private void EnsureTrack()
    {
        if (_track is not null || _codec is null) return;
        try
        {
            var of = _codec.OutputFormat;
            _sampleRate = of.ContainsKey(MediaFormat.KeySampleRate) ? of.GetInteger(MediaFormat.KeySampleRate) : 44100;
            _channels = of.ContainsKey(MediaFormat.KeyChannelCount) ? of.GetInteger(MediaFormat.KeyChannelCount) : 2;
            int pcmEncoding = of.ContainsKey("key-pcm-encoding") ? of.GetInteger("key-pcm-encoding") : (int)Encoding.Pcm16bit;
            _encoding = pcmEncoding == (int)Encoding.PcmFloat ? Encoding.PcmFloat : Encoding.Pcm16bit;
            // 声道掩码: 解码器给了就用它的口径; 没给按声道数映射, 5.1/7.1 片源不能按立体声解释(否则声音乱)
            ChannelOut channelMask;
            if (of.ContainsKey(MediaFormat.KeyChannelMask))
            {
                channelMask = (ChannelOut)of.GetInteger(MediaFormat.KeyChannelMask);
            }
            else
            {
                channelMask = _channels switch
                {
                    1 => ChannelOut.Mono,
                    2 => ChannelOut.Stereo,
                    4 => ChannelOut.Quad,
                    6 => ChannelOut.FivePointOne,
                    8 => ChannelOut.SevenPointOne,
                    _ => ChannelOut.Stereo,
                };
            }
            int minBuf = AudioTrack.GetMinBufferSize(_sampleRate, channelMask, _encoding);
            var attrs = new AudioAttributes.Builder();
            attrs.SetUsage(AudioUsageKind.Media);
            attrs.SetContentType(AudioContentType.Movie);
            var fmt = new AudioFormat.Builder();
            fmt.SetEncoding(_encoding);
            fmt.SetSampleRate(_sampleRate);
            fmt.SetChannelMask(channelMask);
            var tb = new AudioTrack.Builder();
            tb.SetAudioAttributes(attrs.Build()!);
            tb.SetAudioFormat(fmt.Build()!);
            tb.SetTransferMode(AudioTrackMode.Stream);
            tb.SetBufferSizeInBytes(Math.Max(minBuf * 4, 65536));
            _track = tb.Build()!;
            if (_speed != 1f) ApplySpeed(_speed);
            RequestAudioFocus();
            _track.Play();
            IsPlaying = true;
        }
        catch (Exception ex)
        {
            PlatformLog.W($"AudioTrack 建轨失败: {ex.GetType().Name} {ex.Message}");
            _track = null;
        }
    }

    /// <summary>申请音频焦点: 播放时压住其他应用的声音, 不与其他声音叠加。失败只落日志不挡播放。</summary>
    private void RequestAudioFocus()
    {
        try
        {
            var am = (AudioManager?)global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.AudioService);
            if (am is null) return;
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                var ab = new AudioAttributes.Builder();
                ab.SetUsage(AudioUsageKind.Media);
                ab.SetContentType(AudioContentType.Movie);
                var attrs = ab.Build()!;
                var fb = new AudioFocusRequestClass.Builder(AudioFocus.Gain);
                fb.SetAudioAttributes(attrs);
                _focusRequest = fb.Build()!;
                am.RequestAudioFocus(_focusRequest);
            }
            else
            {
#pragma warning disable CS0618
                _focusListener = new NoOpFocusListener();
                am.RequestAudioFocus(_focusListener, global::Android.Media.Stream.Music, AudioFocus.Gain);
#pragma warning restore CS0618
            }
        }
        catch (Exception ex) { PlatformLog.W($"音频焦点申请失败: {ex.GetType().Name} {ex.Message}"); }
    }

    /// <summary>释放音频焦点: 让系统把声音还给其他应用。</summary>
    private void AbandonAudioFocus()
    {
        try
        {
            var am = (AudioManager?)global::Android.App.Application.Context.GetSystemService(global::Android.Content.Context.AudioService);
            if (am is null) return;
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                if (_focusRequest is not null) am.AbandonAudioFocusRequest(_focusRequest);
            }
            else
            {
#pragma warning disable CS0618
                if (_focusListener is not null) am.AbandonAudioFocus(_focusListener);
#pragma warning restore CS0618
            }
        }
        catch (Exception ex) { PlatformLog.W($"音频焦点释放失败: {ex.GetType().Name} {ex.Message}"); }
        finally
        {
            _focusRequest = null;
            _focusListener = null;
        }
    }

    /// <summary>旧接口的占位焦点监听: 只收回调不做事, 焦点策略由播放站自身状态决定。</summary>
    private sealed class NoOpFocusListener : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange(AudioFocus focusChange) { /* 占位: 不响应焦点丢失 */ }
    }

    private void DoSeek(long us)
    {
        try
        {
            _extractor?.SeekTo(us, MediaExtractorSeekTo.ClosestSync);
            _codec?.Flush();
            _eosIn = false;
            _eosOut = false;
            lock (_lock)
            {
                _basePtsUs = us;
                _basePtsSet = true;
                _track?.Pause();
                _track?.Flush();
                if (IsPlaying) _track?.Play();
            }
        }
        catch (Exception ex) { PlatformLog.W($"音频站seek失败: {ex.GetType().Name} {ex.Message}"); }
    }

    /// <summary>跳转到目标时刻（微秒），由泵线程在下一圈执行（避免与喂入竞争）。</summary>
    public void SeekTo(long us)
    {
        _seekTargetUs = us;
        // 泵线程可能正睡在暂停态: 踢一圈
        if (_paused) { _seekTargetUs = us; }
    }

    public void Pause()
    {
        _paused = true;
        try { _track?.Pause(); } catch (Exception ex) { PlatformLog.W($"音频暂停失败: {ex.GetType().Name} {ex.Message}"); }
        IsPlaying = false;
    }

    public void Resume()
    {
        _paused = false;
        try { if (_track is not null && _track.PlayState != PlayState.Playing) _track.Play(); }
        catch (Exception ex) { PlatformLog.W($"音频恢复失败: {ex.GetType().Name} {ex.Message}"); }
        IsPlaying = _track is not null;
    }

    /// <summary>倍速（tempo 口径，不变调）。API 23+；失败保持原速并落日志。</summary>
    public void SetSpeed(float speed)
    {
        _speed = speed;
        if (_track is not null) ApplySpeed(speed);
    }

    private void ApplySpeed(float speed)
    {
        try
        {
            var p = new PlaybackParams();
            p.SetSpeed(speed);
            _track!.PlaybackParams = p;
        }
        catch (Exception ex) { PlatformLog.W($"音频倍速设置失败: {ex.GetType().Name} {ex.Message}"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _pumpThread?.Join(800); } catch (Exception ex) { PlatformLog.W($"音频泵线程收尾异常: {ex.GetType().Name} {ex.Message}"); }
        AbandonAudioFocus();
        try { _track?.Stop(); } catch (Exception ex) { PlatformLog.W($"音频停止异常: {ex.GetType().Name} {ex.Message}"); }
        _track?.Dispose();
        try { _codec?.Stop(); } catch (Exception ex) { PlatformLog.W($"音频解码器停止异常: {ex.GetType().Name} {ex.Message}"); }
        _codec?.Dispose();
        _extractor?.Dispose();
        _cts.Dispose();
        _track = null;
        _codec = null;
        _extractor = null;
        _pumpThread = null;
    }
}
