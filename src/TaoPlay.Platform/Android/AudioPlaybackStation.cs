using System.Threading;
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
    // 平滑时钟 (2026-12-05 真机"很强顿挫感"根因): PlaybackHeadPosition 按混音周期整块推进
    // (一次跳几十毫秒), 直接当时钟会让视频帧调度跟着一跳一停。这里用系统时钟在两次推进
    // 之间线性外推, 播放头追上来就校准锚点; seek/倍速/暂停时重锚。
    // v18: 外推基准升级 AudioTimestamp 硬件时间戳——GetTimestamp 给出 {播放头帧位, 该帧位
    // 对应的系统时刻} 对, 比播放头+当前时刻的组合准 (后者把整块推进的滞后算进时钟);
    // 校准改迟滞口径: 偏差超 30ms 才重锚, 平时只信外推, 消除逐毫秒重锚造成的调度抖动。
    private long _smoothAnchorNs = -1;    // 平滑锚点(系统时刻), -1=待重锚
    private long _smoothAnchorPtsUs;      // 锚点对应的播放位置
    private long _smoothPtsUs = -1;       // 上次输出的平滑位置 (保证时钟不倒退)
    private readonly AudioTimestamp _tsProbe = new();   // 复用的时间戳探针 (只在锁内用)
    private volatile bool _tsUntrusted;   // v19: 硬件时间戳经交叉对账判不可信后, 本会话永久回退播放头口径
    private volatile bool _eosIn;
    private volatile bool _eosOut;
    private volatile bool _paused;
    private float _speed = 1f;
    private long _seekTargetUs = -1;  // 待执行的 seek（微秒；跨线程写读, Interlocked 保可见与原子）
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

    /// <summary>当前播放位置（微秒，按 AudioTimestamp 硬件时间戳推算并经系统时钟平滑；未起播为 0）。</summary>
    public long CurrentPtsUs
    {
        get
        {
            lock (_lock)
            {
                if (!_basePtsSet || _sampleRate <= 0) return _basePtsSet ? _basePtsUs : 0;
                var nowNs = System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000_000L / System.Diagnostics.Stopwatch.Frequency;
                // 采样: 硬件时间戳优先 (帧位+该帧位时刻成对取回), 失败回退播放头+当前时刻
                long raw = 0, rawNs = 0;
                bool haveTs = false;
                try
                {
                    if (!_tsUntrusted && _track?.GetTimestamp(_tsProbe) == true && _tsProbe.NanoTime > 0)
                    {
                        // v19: 交叉对账——时间戳外推到当前的帧位与播放头帧位差超 300ms 即判不可信
                        // (这台机器的 AudioTimestamp 会给出过去时刻的采样, 把锚点反复拽到过去)
                        long head = _track?.PlaybackHeadPosition ?? 0;
                        long tsFramesNow = _tsProbe.FramePosition + (long)((nowNs - _tsProbe.NanoTime) / 1e9 * _sampleRate);
                        long diffFrames = tsFramesNow - head;
                        if (head > 0 && Math.Abs(diffFrames) > _sampleRate * 300L / 1000)
                        {
                            _tsUntrusted = true;
                            PlatformLog.W($"音频时间戳不可信(差{diffFrames * 1000L / _sampleRate}ms), 本会话回退播放头口径");
                        }
                        else
                        {
                            raw = _basePtsUs + _tsProbe.FramePosition * 1_000_000L / _sampleRate;
                            rawNs = _tsProbe.NanoTime;
                            haveTs = true;
                        }
                    }
                    else { raw = 0; rawNs = 0; }
                }
                catch (Exception ex) { PlatformLog.W($"音频时间戳读取失败: {ex.GetType().Name} {ex.Message}"); raw = 0; rawNs = 0; }
                if (!haveTs)
                {
                    long head = 0;
                    try { head = _track?.PlaybackHeadPosition ?? 0; } catch (Exception ex) { PlatformLog.W($"音频播放头读取失败: {ex.GetType().Name} {ex.Message}"); }
                    raw = _basePtsUs + head * 1_000_000L / _sampleRate;
                    rawNs = nowNs;
                }
                bool playing = _track?.PlayState == PlayState.Playing;
                if (!playing || _smoothAnchorNs < 0)
                {
                    // 未起播/暂停/刚 seek 或倍速: 锚到采样点, 不外推
                    _smoothAnchorNs = nowNs;
                    _smoothAnchorPtsUs = raw;
                    _smoothPtsUs = raw;
                    return raw;
                }
                // 锚点外推 + 斜率渐进收敛 (v19): 平滑值与最新采样外推到当前时刻的偏差超 30ms 时,
                // 锚点一次只收回漂移的 1/4, 时钟永远平滑不跳变——v18 的整段重锚在这台机器上被
                // 不可信时间戳反复触发, 叠加"时钟不倒退"钳制把时钟永久冻住 (慢动作根因)。
                var smooth = _smoothAnchorPtsUs + (long)((nowNs - _smoothAnchorNs) / 1000.0 * _speed);
                var rawNow = raw + (long)((nowNs - rawNs) / 1000.0 * _speed);
                var drift = smooth - rawNow;
                if (drift > 30_000 || drift < -30_000)
                {
                    _smoothAnchorNs = nowNs;
                    _smoothAnchorPtsUs = smooth - drift / 4;
                    smooth = smooth - drift / 4;
                }
                if (smooth < _smoothPtsUs) smooth = _smoothPtsUs;   // 时钟不倒退
                _smoothPtsUs = smooth;
                return smooth;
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

            // v18: 音频泵线程同步提到 AboveNormal, 与出帧线程同口径防饿
            _pumpThread = new Thread(PumpLoop) { IsBackground = true, Name = "TaoPlay-Audio", Priority = ThreadPriority.AboveNormal };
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
                var target = Interlocked.Read(ref _seekTargetUs);
                if (target >= 0)
                {
                    DoSeek(target);
                    Interlocked.Exchange(ref _seekTargetUs, -1);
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
                    // EOS 后不退线程: 后续 seek 会复位 _eosIn/_eosOut, 线程得活着接上,
                    // 否则「播完再 seek 回来音频永远无声」。出队 10ms 超时天然节流, 不空转。
                    continue;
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
                _smoothAnchorNs = -1;   // seek 后播放头复位, 平滑时钟重锚
                _tsUntrusted = false;   // v19: seek 重开一局, 时间戳信任重新对账
                _track?.Pause();
                _track?.Flush();
                if (IsPlaying) _track?.Play();
            }
        }
        catch (Exception ex) { PlatformLog.W($"音频站seek失败: {ex.GetType().Name} {ex.Message}"); }
    }

    /// <summary>跳转到目标时刻（微秒），由泵线程在下一圈执行（避免与喂入竞争）。
    /// 泵线程每圈先处理 seek 再看暂停态, 暂停态的 seek 也会执行, 这里只管落目标。</summary>
    public void SeekTo(long us)
    {
        Interlocked.Exchange(ref _seekTargetUs, us);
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
        lock (_lock) { _smoothAnchorNs = -1; }   // 倍速切换后外推速率变化, 重锚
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
