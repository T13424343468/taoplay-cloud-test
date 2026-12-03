namespace TaoPlay.App;

/// <summary>播放会话状态（冻结书 F 口径：空闲/准备/播放/暂停/seek/倍速/画中画）。</summary>
public enum PlaybackState
{
    Idle,
    Preparing,
    Playing,
    Paused,
    Seeking,
    PictureInPicture,
}

/// <summary>播放会话状态机：界面层手势只操作会话，会话驱动管线；非法迁移拒绝并保持原状。</summary>
public sealed class PlaybackSession
{
    private readonly Action<long>? _onPersist;

    public PlaybackSession(Action<long>? onPersist = null) => _onPersist = onPersist;

    public PlaybackState State { get; private set; } = PlaybackState.Idle;
    public long PositionUs { get; private set; }
    public long DurationUs { get; private set; }
    public float Speed { get; private set; } = 1.0f;

    /// <summary>状态变化事件（可观测口径）：每次 State 变更后触发，参数为新状态。</summary>
    public event Action<PlaybackState>? StateChanged;

    private void SetState(PlaybackState next)
    {
        if (State == next) return;
        State = next;
        StateChanged?.Invoke(next);
    }

    /// <summary>倍速档位表（旧版沿用口径）。</summary>
    public static readonly float[] SpeedTable = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f, 3.0f };

    public void Open(long durationUs)
    {
        DurationUs = durationUs;
        PositionUs = 0;
        SetState(PlaybackState.Preparing);
    }

    public void MarkReady()
    {
        if (State == PlaybackState.Preparing) SetState(PlaybackState.Playing);
    }

    public void Tick(long positionUs)
    {
        if (State is PlaybackState.Playing or PlaybackState.PictureInPicture)
        {
            PositionUs = Math.Clamp(positionUs, 0, DurationUs);
        }
    }

    public bool Play()
    {
        if (State != PlaybackState.Paused && State != PlaybackState.Preparing) return false;
        SetState(PlaybackState.Playing);
        return true;
    }

    public bool Pause()
    {
        if (State != PlaybackState.Playing) return false;
        SetState(PlaybackState.Paused);
        Persist();
        return true;
    }

    /// <summary>拖动 seek：落点重定位，seek 期间状态置 Seeking，完成后回 Playing。</summary>
    public bool SeekTo(long positionUs)
    {
        if (State is not (PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Seeking)) return false;
        SetState(PlaybackState.Seeking);
        PositionUs = Math.Clamp(positionUs, 0, DurationUs);
        SetState(PlaybackState.Playing);
        Persist();
        return true;
    }

    /// <summary>倍速：逐帧仍过 AI 不跳帧，节奏跟播放走（选 A 落法在管线层）。</summary>
    public bool SetSpeed(float speed)
    {
        if (!SpeedTable.Contains(speed)) return false;
        Speed = speed;
        return true;
    }

    public bool EnterPip()
    {
        if (State != PlaybackState.Playing) return false;
        SetState(PlaybackState.PictureInPicture);
        return true;
    }

    public bool ExitPip()
    {
        if (State != PlaybackState.PictureInPicture) return false;
        SetState(PlaybackState.Playing);
        return true;
    }

    /// <summary>退出即存续播点。</summary>
    public void Close()
    {
        Persist();
        SetState(PlaybackState.Idle);
    }

    private void Persist() => _onPersist?.Invoke(PositionUs);
}
