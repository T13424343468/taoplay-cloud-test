using System;
using System.Linq;
using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using TaoPlay.Phone.Bll;
using TaoPlay.Phone.Model;
using TaoAura.Video;


namespace TaoPlay.Phone
{
    /// <summary>TaoPlay 手机版 — 播放页 (partial): 手势 / 控制条 / 锁定 / 画中画 / 倍速 / 投屏 / 字幕音轨。</summary>
    public partial class MainActivity
    {
        // 画面载体: 自写纹理视图 (退后台不回收画面层, 回前台原样保留)
        private PlaybackCarrier _carrier = null!;

        // ================= 界面构建 =================

        private void BuildPlayer()
        {
            _playerPanel = new FrameLayout(this);
            _playerPanel.SetBackgroundColor(Color.Black);   // 黑底: 等比缩放的黑边区透黑, 不再发白
            // 画面载体: 自写纹理视图——SurfaceView 退后台整层回收, 回前台重建时序在真机
            // 出现画面缩成贴底横条; TextureView 是普通视图层, 退后台不销毁, 回前台画面原样保留。
            _carrier = new PlaybackCarrier(this, _host);
            _playerPanel.AddView(_carrier, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

            // 手势层 (v3.9 修「控制条按钮点了没反应」): 紧贴视频之上、控制条/顶栏之下 ——
            // 以前它盖在顶栏和底栏上面, 触摸先被它整层吃掉, 暂停/主页/锁定/更多全收不到点击;
            // 现在控制 UI 永远在手势层之上, 按钮优先拿到触摸, 视频区域才走手势。
            var gestureLayer = new View(this);
            var detector = new GestureDetector(this, new PlayerGestures(this));
            gestureLayer.Touch += (s, e) =>
            {
                detector.OnTouchEvent(e.Event!);
                if (e.Event!.Action == MotionEventActions.Up)
                {
                    FinishGesture();
                    EndRateBoost();
                    ScheduleHide();
                }
                e.Handled = true;   // 这一层不与任何按钮重叠, 完整消费手势序列, 单击呼出才稳定
            };
            _playerPanel.AddView(gestureLayer, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

            // 居中手势提示: 实底圆角胶囊 (深底浅字), 视频再暗也看得清
            _gestureHint = new TextView(this) { TextSize = 18, Visibility = ViewStates.Gone };
            _gestureHint.SetTextColor(TaoTheme.Bg);
            var hintBg = new GradientDrawable();
            hintBg.SetCornerRadius(TaoUi.Dp(this, 24));
            hintBg.SetColor(TaoTheme.TextMain);
            _gestureHint.Background = hintBg;
            _gestureHint.SetPadding(TaoUi.Dp(this, 28), TaoUi.Dp(this, 14), TaoUi.Dp(this, 28), TaoUi.Dp(this, 14));
            _playerPanel.AddView(_gestureHint, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));

            // v3.13 顶部控制行 (对照参考图, 竖横屏同布局):
            // 左上 返回+文件名; 右上 投屏+更多 —— 统一 40dp 正圆玻璃钮
            var topBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            topBar.SetGravity(GravityFlags.CenterVertical);
            // v3.22.4 (老板口径): 顶部按钮组上下留白对称——按钮离状态栏的距离=离菜单底线的距离,
            // 按钮在栏内垂直居中, 挖孔屏随状态栏高度自然让位, 视觉不挤不贴
            topBar.SetPadding(TaoUi.Dp(this, 12), TaoUi.StatusBarHeight(this) + TaoUi.Dp(this, 8), TaoUi.Dp(this, 12), TaoUi.Dp(this, 8));
            _backBtn = TaoUi.MakeGlassBtn(this, IconKind.Back, 18, () => { _host.Stop(); ShowPlayer(false); });
            topBar.AddView(_backBtn, TaoUi.Dp(this, 40), TaoUi.Dp(this, 40));
            _title = new TextView(this) { Text = "", TextSize = 15 };
            _title.SetMaxLines(1);
            _title.SetTextColor(PlayerText());
            _title.SetPadding(TaoUi.Dp(this, 10), 0, TaoUi.Dp(this, 10), 0);
            // 标题行高 40dp 垂直居中: 文字正对两侧钮的中心线
            topBar.AddView(_title, new LinearLayout.LayoutParams(0, TaoUi.Dp(this, 40), 1f) { Gravity = GravityFlags.CenterVertical });
            _castBtn = TaoUi.MakeGlassBtn(this, IconKind.Cast, 18, ShowCastDialog);   // v3.13 投屏升级为顶栏直达
            topBar.AddView(_castBtn, TaoUi.Dp(this, 40), TaoUi.Dp(this, 40));
            _playerMoreBtn = TaoUi.MakeGlassBtn(this, IconKind.More, 18, ShowMoreMenu);
            topBar.AddView(_playerMoreBtn, new LinearLayout.LayoutParams(TaoUi.Dp(this, 40), TaoUi.Dp(this, 40)) { LeftMargin = TaoUi.Dp(this, 6) });

            // v3.20.5 状态文字迁至底栏中间区, 顶栏恢复单行; 状态条随控制条整体显隐, 无独立底栏
            topBar.SetBackgroundColor(Scrim());
            _playerTopBar = topBar;
            _playerPanel.AddView(topBar, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top));

            // v3.22.4 (老板拍板): 锁定键只在菜单呼出时出现——移入顶栏, 与菜单同进同退, 不再常驻画面右侧
            _lockBtn = TaoUi.MakeGlassBtn(this, IconKind.Lock, 18, ToggleLock);
            topBar.AddView(_lockBtn, new LinearLayout.LayoutParams(TaoUi.Dp(this, 40), TaoUi.Dp(this, 40)) { LeftMargin = TaoUi.Dp(this, 6) });

            // v3.22.4 中央播放浮钮: 暂停态亮在画面正中, 播放态消失 (按钮只反映真实状态)
            _centerPlayBtn = TaoUi.MakeGlassBtn(this, IconKind.Play, 26, TogglePauseBtn);
            _centerPlayBtn.Visibility = ViewStates.Gone;
            _playerPanel.AddView(_centerPlayBtn, new FrameLayout.LayoutParams(TaoUi.Dp(this, 64), TaoUi.Dp(this, 64), GravityFlags.Center));

            // 锁定后的解锁按钮: v3.22.4 按老板全盘设计改中央——锁定时点屏幕只在画面正中短暂亮解锁键, 2.5 秒无操作自动消失
            _unlockBtn = TaoUi.MakeGlassBtn(this, IconKind.LockOpen, 18, ToggleLock);
            _unlockBtn.Visibility = ViewStates.Gone;

            // 底部控制条
            var controls = new LinearLayout(this) { Orientation = Orientation.Vertical };
            _controls = controls;
            controls.SetBackgroundColor(Scrim(160));
            controls.SetPadding(TaoUi.Dp(this, 20), TaoUi.Dp(this, 8), TaoUi.Dp(this, 20), TaoUi.Dp(this, 12));

            _playerStatus = new TextView(this) { TextSize = 13, Visibility = ViewStates.Gone };
            _playerStatus.SetTextColor(PlayerTextSub());
            controls.AddView(_playerStatus, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            _seek = new SeekBar(this);
            _seek.Max = 1000;
            _seek.StartTrackingTouch += (s, e) =>
            {
                _seekDragging = true;
                // 拖动进度期间冻结自动隐藏, 防止拖到一半控制条收起把手势打断 (横屏全屏时最明显)
                if (_hideRun != null) _uiHandler.RemoveCallbacks(_hideRun);
            };
            _seek.StopTrackingTouch += (s, e) =>
            {
                _seekDragging = false;
                var len = _host.DurationMs;
                if (len > 0)
                {
                    var target = _seek.Progress * len / 1000;
                    _host.SeekTo(target);
                }
                if (_seekPreview != null) _seekPreview.Visibility = ViewStates.Gone;   // v3.18.6: 松手收预览
                ScheduleHide();
            };
            // v3.18.6 拖动中: 实时显示拖到的时间 + 就近抽帧小预览 (200ms 节流, 秒级缓存)
            _seek.ProgressChanged += (s, e) =>
            {
                if (!e.FromUser) return;
                var len = _host.DurationMs;
                if (len <= 0) return;
                UpdateSeekPreview(_seek.Progress * len / 1000);
            };
            // v3.13 进度行 (对照参考图): 当前时间 — 进度条 — 总时长, 全屏钮收在行尾
            var seekRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            seekRow.SetGravity(GravityFlags.CenterVertical);
            _timeCur = new TextView(this) { Text = "00:00", TextSize = 12 };
            _timeCur.SetTextColor(PlayerTextSub());
            seekRow.AddView(_timeCur, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            seekRow.AddView(_seek, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
            { LeftMargin = TaoUi.Dp(this, 6), RightMargin = TaoUi.Dp(this, 6) });
            _timeDur = new TextView(this) { Text = "00:00", TextSize = 12 };
            _timeDur.SetTextColor(PlayerTextSub());
            seekRow.AddView(_timeDur, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            _fullscreenBtn = TaoUi.MakeGlassBtn(this, _fullscreen ? IconKind.FullscreenExit : IconKind.Fullscreen, 18, ToggleFullscreen);
            seekRow.AddView(_fullscreenBtn, new LinearLayout.LayoutParams(TaoUi.Dp(this, 40), TaoUi.Dp(this, 40)) { LeftMargin = TaoUi.Dp(this, 6) });
            _fullscreenBtn.Visibility = AppSettings.Current.AutoRotate ? ViewStates.Gone : ViewStates.Visible; // v3.12 自动旋转开=全屏钮收起
            controls.AddView(seekRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            // v3.13 底行 (对照参考图): 上一集/播放暂停/下一集 靠左, 倍速 靠右 —— 统一 40dp 正圆钮, 整块可点
            var bottomRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            bottomRow.SetGravity(GravityFlags.CenterVertical);
            void Mk(IconKind kind, Action click)
            {
                var b = TaoUi.MakeGlassBtn(this, kind, 18, click);
                var lp = new LinearLayout.LayoutParams(TaoUi.Dp(this, 40), TaoUi.Dp(this, 40));
                lp.LeftMargin = TaoUi.Dp(this, 6);
                lp.RightMargin = TaoUi.Dp(this, 6);
                bottomRow.AddView(b, lp);
            }
            Mk(IconKind.Prev, () => _host.PlayPrevious());
            _pauseBtn = TaoUi.MakeGlassBtn(this, IconKind.Pause, 20, TogglePauseBtn);
            bottomRow.AddView(_pauseBtn, new LinearLayout.LayoutParams(TaoUi.Dp(this, 40), TaoUi.Dp(this, 40)) { LeftMargin = TaoUi.Dp(this, 10), RightMargin = TaoUi.Dp(this, 10) });
            Mk(IconKind.Next, () => _host.PlayNext());
            // v3.20.7 状态字不在画面中间晃, 紧挨左侧三个按钮靠左; 上下两行小字垂直居中
            var midStatus = new LinearLayout(this) { Orientation = Orientation.Vertical };
            midStatus.SetGravity(GravityFlags.CenterVertical | GravityFlags.Left);
            _aiStatusFps = new TextView(this) { Text = "", TextSize = 11, Gravity = GravityFlags.Left };
            _aiStatusFps.SetMaxLines(1);
            _aiStatusFps.SetTextColor(PlayerText());
            _aiStatusFps.Alpha = 0.85f;
            midStatus.AddView(_aiStatusFps, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            _aiStatusRes = new TextView(this) { Text = "", TextSize = 11, Gravity = GravityFlags.Left };
            _aiStatusRes.SetMaxLines(1);
            _aiStatusRes.SetTextColor(PlayerText());
            _aiStatusRes.Alpha = 0.85f;
            midStatus.AddView(_aiStatusRes, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            bottomRow.AddView(midStatus, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f) { LeftMargin = TaoUi.Dp(this, 6), RightMargin = TaoUi.Dp(this, 6) });
            _speedBtn = new TextView(this) { Text = SpeedLabel(), TextSize = 15, Gravity = GravityFlags.Center };
            _speedBtn.SetTextColor(PlayerText());
            _speedBtn.SetPadding(TaoUi.Dp(this, 10), 0, TaoUi.Dp(this, 10), 0);
            _speedBtn.Click += (s, e) => ShowSpeedDialog();
            bottomRow.AddView(_speedBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, TaoUi.Dp(this, 40)));
            controls.AddView(bottomRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            { TopMargin = TaoUi.Dp(this, 4) });

            _playerPanel.AddView(controls, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom));

            // v3.18.6 拖动进度预览浮层: 控制条之上、解锁钮之下, 拖动中才可见
            BuildSeekPreview();
            _playerPanel.AddView(_seekPreview!, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom | GravityFlags.CenterHorizontal));
            if (!_seekPreviewWired)
            {
                _seekPreviewWired = true;
                _host.CurrentPathChanged += _ => ReleaseSeekPreviewResources();   // 换片: 清缓存 + 重绑取帧器
            }

            // 解锁按钮在控制条之后挂载 (z 最高): 锁定时控制条/顶栏都隐藏, 只有它能点
            // v3.22.4 解锁钮改画面正中央 (老板全盘设计: 锁定后点屏幕短暂亮起, 2.5 秒自动消失)
            _playerPanel.AddView(_unlockBtn, new FrameLayout.LayoutParams(TaoUi.Dp(this, 56), TaoUi.Dp(this, 56), GravityFlags.Center));

            _root.AddView(_playerPanel, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
            _playerPanel.Visibility = ViewStates.Gone;

            // 播放内核只在首次构建时初始化; 主题原位重绘时只重挂画面出口 (v3.13)
            if (_hostInit) _host.AttachView(_carrier);
            else
            {
                _host.Init(_carrier);
                _hostInit = true;
            }

            // v3.17.0 用户定（2026-11-07）：播放页强行用满设备最高刷新率 + 走系统视频优化通道
            //（画面挂稳前后各应用一次, 双保险都拿到 Surface）
            ApplyDisplayBoost();
            _carrier.PostDelayed(new Java.Lang.Runnable(ApplyDisplayBoost), 1500);

            // 恢复上次记忆的倍速
            var savedRate = (float)AppSettings.Current.PlaybackRate;
            if (savedRate > 0 && Math.Abs(savedRate - 1f) > 0.01f)
            {
                _currentRate = savedRate;
                _host.SetRate(savedRate);
                _speedBtn!.Text = SpeedLabel();   // v3.13 倍速钮同步显示记忆倍率
            }
        }

        // ================= v3.18.6 拖动进度条预览 =================

        /// <summary>构建拖动预览浮层: 预览图 + 时间, 深色圆角, 默认隐藏</summary>
        private void BuildSeekPreview()
        {
            var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
            panel.SetGravity(GravityFlags.Center);
            var bg = new GradientDrawable();
            bg.SetCornerRadius(TaoUi.Dp(this, 10));
            bg.SetColor(Color.Argb(215, 0, 0, 0));
            panel.Background = bg;
            panel.SetPadding(TaoUi.Dp(this, 5), TaoUi.Dp(this, 5), TaoUi.Dp(this, 5), TaoUi.Dp(this, 5));
            panel.Visibility = ViewStates.Gone;

            var img = new ImageView(this);
            img.SetScaleType(ImageView.ScaleType.FitCenter);
            img.SetBackgroundColor(Color.Black);   // 黑底: 预览图等比居中, 不拉伸填满
            panel.AddView(img, new LinearLayout.LayoutParams(TaoUi.Dp(this, 160), TaoUi.Dp(this, 90)));

            var time = new TextView(this) { TextSize = 13, Gravity = GravityFlags.Center };
            time.SetTextColor(Color.White);
            panel.AddView(time, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            { TopMargin = TaoUi.Dp(this, 2) });

            _seekPreview = panel;
            _seekPrevImg = img;
            _seekPrevTime = time;
        }

        /// <summary>拖动中: 更新时间文本, 秒级缓存命中即贴图; 未命中按 200ms 节流后台抽帧。
        /// 路径失效只显时间不出图。</summary>
        private void UpdateSeekPreview(long ms)
        {
            if (_seekPreview == null || _seekPrevImg == null || _seekPrevTime == null) return;
            _seekPrevTime.Text = FormatMs(ms);
            if (_seekPreview.Visibility != ViewStates.Visible)
            {
                var lp = (FrameLayout.LayoutParams)_seekPreview.LayoutParameters!;
                lp.BottomMargin = (_controls?.Height ?? 0) + TaoUi.Dp(this, 10);   // 悬在控制条上方
                _seekPreview.Visibility = ViewStates.Visible;
            }

            var path = _host.CurrentPath;
            // 本地文件可取帧预览; 其他来源只显时间
            if (string.IsNullOrEmpty(path) || path[0] != '/')
            {
                _seekPrevImg.Visibility = ViewStates.Gone;
                return;
            }
            _seekPrevImg.Visibility = ViewStates.Visible;

            var sec = (int)(ms / 1000);
            lock (_seekFrames)
            {
                if (_seekFrames.TryGetValue(sec, out var hit))
                {
                    if (hit != null) _seekPrevImg.SetImageBitmap(hit);
                    else _seekPrevImg.SetImageBitmap(null);   // 负缓存: 该秒取不出帧, 时间照显
                    return;
                }
            }
            var now = System.Environment.TickCount64;
            if (now - _seekLastFetchMs < 200) return;   // 抽帧节流
            _seekLastFetchMs = now;
            var imgRef = _seekPrevImg;
            System.Threading.Tasks.Task.Run(() =>
            {
                var bmp = GetSeekFrame(path, sec);
                lock (_seekFrames)
                {
                    if (_seekFrames.Count >= 120) _seekFrames.Clear();   // 封顶防涨内存
                    _seekFrames[sec] = bmp;
                }
                RunOnUiThread(() =>
                {
                    // 只在仍在拖动且没换片时回贴, 防旧帧盖住新位置
                    if (_seekDragging && imgRef.IsAttachedToWindow && _host.CurrentPath == path && bmp != null)
                        imgRef.SetImageBitmap(bmp);
                });
            });
        }

        /// <summary>就近取帧: API 27+ 按目标尺寸缩放取 (ClosestSync 寻址最快), 低版本整帧取</summary>
        private Bitmap? GetSeekFrame(string path, int sec)
        {
            try
            {
                lock (_seekRetrLock)
                {
                    if (_seekRetr == null || _seekRetrPath != path)
                    {
                        try { _seekRetr?.Release(); } catch { /* 释放失败换新实例即可 */ }
                        _seekRetr = new global::Android.Media.MediaMetadataRetriever();
                        _seekRetr.SetDataSource(path);
                        _seekRetrPath = path;
                    }
                    long us = sec * 1000000L;
                    if (OperatingSystem.IsAndroidVersionAtLeast(27))
                        return _seekRetr.GetScaledFrameAtTime(us, global::Android.Media.Option.ClosestSync, TaoUi.Dp(this, 160), TaoUi.Dp(this, 90));
                    return _seekRetr.GetFrameAtTime(us, global::Android.Media.Option.ClosestSync);
                }
            }
            catch
            {
                return null;   // 取帧失败走负缓存, 时间照显
            }
        }

        /// <summary>换片/退出时清预览缓存并释放取帧器 (线程安全)</summary>
        internal void ReleaseSeekPreviewResources()
        {
            lock (_seekFrames) { _seekFrames.Clear(); }
            lock (_seekRetrLock)
            {
                try { _seekRetr?.Release(); } catch { /* 兜底: 置空即弃 */ }
                _seekRetr = null;
                _seekRetrPath = null;
            }
        }

        /// <summary>播放页压暗底 (视频上的浮层), 随主题微调保持字色可辨</summary>
        private static Color Scrim(int alpha = 120) => Color.Argb(alpha, 0, 0, 0);

        /// <summary>播放页浮层主文字: 黑底上固定浅色, 不随主题深色字走 (黑底修复连带)。</summary>
        private static Color PlayerText() => Color.Argb(255, 235, 235, 235);

        /// <summary>播放页浮层次文字: 黑底上固定灰浅色。</summary>
        private static Color PlayerTextSub() => Color.Argb(255, 170, 170, 170);

        // ================= 播放页切换 =================

        /// <summary>v3.12 旋转模式统一出口: 全屏必横屏; 非全屏按「自动旋转」设置, 开=陀螺仪接管(全屏钮收起), 关=竖屏持稳(全屏钮手动切)</summary>
        private void ApplyRotationMode()
        {
            RequestedOrientation = _fullscreen
                ? ScreenOrientation.SensorLandscape
                : (AppSettings.Current.AutoRotate ? ScreenOrientation.FullSensor : ScreenOrientation.Portrait);
            if (_fullscreenBtn != null)
                _fullscreenBtn.Visibility = AppSettings.Current.AutoRotate ? ViewStates.Gone : ViewStates.Visible;
        }

        internal void ShowPlayer(bool show)
        {
            _inPlayer = show;
            _playerPanel.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
            _homePanel.Visibility = show ? ViewStates.Gone : ViewStates.Visible;
            // v3.16: 播放时接管息屏策略保持常亮, 离开播放页交还系统
            try
            {
                if (show) Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
                else Window!.ClearFlags(WindowManagerFlags.KeepScreenOn);
            }
            catch (Exception ex) { AppLog.W($"[safe] 常亮旗标设置失败: {ex.Message}"); }
            if (show)
            {
                _homeHint.Visibility = ViewStates.Gone;
                if (_selectMode) ExitSelectMode();
                ApplyRotationMode();
                var cur = _host.CurrentPath;
                _title.Text = cur == null ? "" : System.IO.Path.GetFileName(cur);
                // v3.11 修「有声音没画面」: 面板刚显示出来, 等布局落定后把画面出口重挂一次
                _carrier.Post(() => _host.ReattachVideoView());
                // v3.20.6 增强状态小字定时刷新: 增强跑出规格/档位变化自动上屏 (竖横屏同一套控制条都显示)
                StartAiStatusTicker();
            }
            else
            {
                _aiStatusTicker = false;   // 离开播放页停掉状态字刷新
                // 回主页固定竖屏 (修复: 全屏横屏播放时点主页, 主页也横着显示)
                RequestedOrientation = ScreenOrientation.Portrait;
                if (_locked) { _locked = false; if (_unlockBtn != null) _unlockBtn.Visibility = ViewStates.Gone; }
                // 离开播放页必须收尾: 停播 (任何路径回列表都不能留着声音)
                _host.Stop();
                StartScan(); // 回主页刷新一遍
            }
        }

        // ================= 画中画 =================

        internal void EnterPipMode()
        {
            try
            {
                _controls.Visibility = ViewStates.Gone;
                _playerTopBar.Visibility = ViewStates.Gone;
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    EnterPictureInPictureMode(new PictureInPictureParams.Builder().Build()!);
            }
            catch (Exception ex) { TaoUi.Toast(this, "这台系统不支持画中画: " + ex.Message); }
        }

        public override void OnPictureInPictureModeChanged(bool isInPip, global::Android.Content.Res.Configuration? newConfig)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                base.OnPictureInPictureModeChanged(isInPip, newConfig);
            if (!isInPip && _controls != null)
            {
                _controls.Visibility = ViewStates.Visible;
                _playerTopBar.Visibility = ViewStates.Visible;
                UpdateAiStatusText();   // v3.20.3 顶栏唤出即刷新增强状态
            }
        }

        // ================= 全屏 =================

        internal void ToggleFullscreen()
        {
            _fullscreen = !_fullscreen;
            // 全屏 = 锁定横屏; 退出全屏 = 按自动旋转设置交还 (开=陀螺仪, 关=竖屏)
            ApplyRotationMode();
            var decor = Window!.DecorView!;
            if (_fullscreen)
#pragma warning disable CS0618 // API 30 以下沉浸式唯一通道; 30+ 由系统按 flags 兼容处理
                decor.SystemUiVisibility = (StatusBarVisibility)(SystemUiFlags.HideNavigation | SystemUiFlags.Fullscreen | SystemUiFlags.ImmersiveSticky | SystemUiFlags.LayoutHideNavigation | SystemUiFlags.LayoutFullscreen | SystemUiFlags.LayoutStable);
#pragma warning restore CS0618
            else
#pragma warning disable CS0618
                decor.SystemUiVisibility = StatusBarVisibility.Visible;
#pragma warning restore CS0618
            if (_fullscreenBtn is FrameLayout fb) TaoUi.SetGlassIcon(fb, _fullscreen ? IconKind.FullscreenExit : IconKind.Fullscreen);
            TaoUi.Toast(this, _fullscreen ? "已进入全屏" : "已退出全屏");
        }

        // ================= 播放锁定 =================

        /// <summary>锁定 (v3.22.4 老板全盘设计): 收干净全部控件进纯看片态, 锁定保留过切后台;
        /// 解锁键只在点屏幕时短暂亮 2.5 秒; 手势/呼出全失效; 返回键需两次确认防误退。</summary>
        internal void ToggleLock()
        {
            _locked = !_locked;
            if (_locked)
            {
                RequestedOrientation = ScreenOrientation.Locked;
                _controls.Visibility = ViewStates.Gone;
                _playerTopBar.Visibility = ViewStates.Gone;   // 锁定键在顶栏内, 随栏一起收
                _gestureHint.Visibility = ViewStates.Gone;
                _centerPlayBtn!.Visibility = ViewStates.Gone;
                if (_seekPreview != null) _seekPreview.Visibility = ViewStates.Gone;
                _unlockBtn!.Visibility = ViewStates.Gone;
                TaoUi.Toast(this, "已锁定");
            }
            else
            {
                ApplyRotationMode(); // 解锁后按自动旋转设置恢复方向
                _unlockBtn!.Visibility = ViewStates.Gone;
                _controls.Visibility = ViewStates.Visible;
                _playerTopBar.Visibility = ViewStates.Visible;
                UpdatePlaybackUi();   // 解锁恢复画面控制与真实播放状态一致
                UpdateAiStatusText();
                ScheduleHide();
                TaoUi.Toast(this, "已解锁");
            }
        }

        /// <summary>锁定态点屏幕: 只在画面正中短暂亮解锁键 (v3.22.4), 2.5 秒无操作自动消失防手滑;
        /// 非锁定态走正常菜单呼出。</summary>
        private void FlashUnlockKey()
        {
            _uiHandler.RemoveCallbacks(_hideUnlockRun!);
            _unlockBtn!.Visibility = ViewStates.Visible;
            _uiHandler.PostDelayed(_hideUnlockRun = new Java.Lang.Runnable(() =>
            {
                if (_locked) _unlockBtn!.Visibility = ViewStates.Gone;
            }), 2500);
        }

        // ================= 手势 =================

        internal void GestureDown(MotionEvent e)
        {
            if (_locked) return;
            _gLastX = e.GetX(); _gLastY = e.GetY();
            _gMode = 0; _gSeekMs = 0;
        }

        internal void GestureScroll(MotionEvent? e1, MotionEvent? e2, float dx, float dy)
        {
            if (_locked || e1 == null || e2 == null) return;
            var w = Math.Max(_playerPanel.Width, 1);
            var h = Math.Max(_playerPanel.Height, 1);
            var totalDx = e2.GetX() - _gLastX;
            var totalDy = e2.GetY() - _gLastY;
            if (_gMode == 0)
                _gMode = Math.Abs(totalDx) > Math.Abs(totalDy) ? 1 : (e1.GetX() < w / 2f ? 2 : 3);

            if (_gMode == 1)          // 水平滑动: 快进/快退 (v3.16 参考手机预装播放器口径: 一屏宽≈2分钟)
            {
                const float span = 120000f;
                _gSeekMs = (long)(totalDx / w * span);
                ShowHint((_gSeekMs >= 0 ? "快进 " : "快退 ") + FormatMs(Math.Abs(_gSeekMs)));
            }
            else if (_gMode == 2)     // 左侧上下滑: 亮度
            {
                var attr = Window!.Attributes!;
                float cur = attr.ScreenBrightness < 0 ? 0.5f : attr.ScreenBrightness;
                var nb = Math.Clamp(cur - totalDy / h, 0.01f, 1f);
                attr.ScreenBrightness = nb;
                Window.Attributes = attr;
                ShowHint($"亮度 {(int)(nb * 100)}%");
            }
            else                      // 右侧上下滑: 音量
            {
                var am = (global::Android.Media.AudioManager)GetSystemService(AudioService)!;
                int max = am.GetStreamMaxVolume(global::Android.Media.Stream.Music);
                int cur = am.GetStreamVolume(global::Android.Media.Stream.Music);
                int step = (int)(-totalDy / h * max);
                int target = Math.Clamp(cur + step, 0, max);
                if (target != cur) am.SetStreamVolume(global::Android.Media.Stream.Music, target, global::Android.Media.VolumeNotificationFlags.ShowUi);
                ShowHint($"音量 {target * 100 / max}%");
            }
        }

        internal void FinishGesture()
        {
            if (_gMode == 1 && _gSeekMs != 0)
            {
                var target = Math.Max(0, _lastPosMs + _gSeekMs);
                _host.SeekTo(target);
            }
            _gMode = 0;
        }

        // ================= 物理音量键 =================

        // v3.18.2: 物理音量键不再接管, 完全交给系统默认流程——步进与系统自带播放器同款
        // (每按一下±1格, 总格数以机型为准, 常见 15 格), 提示浮层也由系统出, 应用内不再自绘提示。

        // ================= 长按倍速 =================

        /// <summary>长按倍速: 按住 3x 快进, 松手恢复原速</summary>
        internal void StartRateBoost()
        {
            if (_locked || _boosting || !_host.IsPlaying) return;
            _boosting = true;
            _boostRate = _currentRate;
            _host.SetRate(3f);
            ShowHint("3x 快进中 ▶▶▶");
        }

        internal void EndRateBoost()
        {
            if (!_boosting) return;
            _boosting = false;
            _host.SetRate(_boostRate);
            ShowHint("恢复 " + _boostRate + "x");
        }

        internal void TogglePauseByGesture()
        {
            if (_locked) return;
            if (_host.IsPlaying) { _host.Pause(); _controls.Visibility = ViewStates.Visible; _playerTopBar.Visibility = ViewStates.Visible; UpdateAiStatusText(); ScheduleHide(); }
            else _host.Play();
            UpdatePlaybackUi();   // v3.22.4: 手势双击后按钮同步真实状态
        }

        internal void ToggleControls()
        {
            if (_locked) { FlashUnlockKey(); return; } // v3.22.4: 锁定态点屏幕只短暂亮解锁键, 菜单不呼出
            var v = _controls.Visibility == ViewStates.Visible ? ViewStates.Gone : ViewStates.Visible;
            _controls.Visibility = v;
            _playerTopBar.Visibility = v;
            if (v == ViewStates.Visible) ScheduleHide();
            else if (_hideRun != null) _uiHandler.RemoveCallbacks(_hideRun);
        }

        /// <summary>按钮只反映真实状态 (v3.22.4 老板口径): 任何原因的播放/暂停变化都走这里统一刷——
        /// 播放中=底部暂停键+中间无浮层; 暂停=底部播放键+画面正中亮播放钮。</summary>
        internal void UpdatePlaybackUi()
        {
            bool playing = _host.IsPlaying;
            TaoUi.SetGlassIcon(_pauseBtn!, playing ? IconKind.Pause : IconKind.Play);
            if (_locked) { _centerPlayBtn!.Visibility = ViewStates.Gone; return; }
            _centerPlayBtn!.Visibility = playing ? ViewStates.Gone : (_inPlayer ? ViewStates.Visible : ViewStates.Gone);
        }

        private void ScheduleHide()
        {
            if (_hideRun != null) _uiHandler.RemoveCallbacks(_hideRun);
            _hideRun = new Java.Lang.Runnable(() =>
            {
                _controls.Visibility = ViewStates.Gone;
                _playerTopBar.Visibility = ViewStates.Gone;
                _gestureHint.Visibility = ViewStates.Gone;
            });
            _uiHandler.PostDelayed(_hideRun, 3500);
        }

        private void ShowHint(string text)
        {
            _gestureHint.Text = text;
            _gestureHint.Visibility = ViewStates.Visible;
        }

        private class PlayerGestures : Java.Lang.Object, GestureDetector.IOnGestureListener, GestureDetector.IOnDoubleTapListener
        {
            private readonly MainActivity _a;
            public PlayerGestures(MainActivity a) { _a = a; }
            public bool OnDown(MotionEvent e) { _a.GestureDown(e); return true; }
            public bool OnFling(MotionEvent? e1, MotionEvent? e2, float vx, float vy) => false;
            public void OnLongPress(MotionEvent e) { _a.StartRateBoost(); }
            public bool OnScroll(MotionEvent? e1, MotionEvent? e2, float dx, float dy) { _a.GestureScroll(e1, e2, dx, dy); return true; }
            public bool OnSingleTapUp(MotionEvent e) => true;
            public void OnShowPress(MotionEvent e) { }
            public bool OnSingleTapConfirmed(MotionEvent e) { _a.ToggleControls(); return true; }
            public bool OnDoubleTap(MotionEvent e) { _a.TogglePauseByGesture(); return true; }
            public bool OnDoubleTapEvent(MotionEvent e) => false;
        }

        // ================= 对话框: 倍速 / 更多 / 比例 / 轨道 / 投屏 =================

        private void SaveRate()
        {
            AppSettings.Current.PlaybackRate = _currentRate;
            SaveSettingsSafe();
        }

        /// <summary>倍速: 卡片选项列表</summary>
        internal void ShowSpeedDialog()
        {
            float[] rates = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f, 3.0f };
            var labels = new string[rates.Length];
            for (int i = 0; i < rates.Length; i++)
                labels[i] = (Math.Abs(rates[i] - _currentRate) < 0.01f ? "●  " : "○  ")
                    + (rates[i] == 1.0f ? "1.0x (正常)" : rates[i] + "x");
            TaoPopup.ShowListDialog(this, "倍速", labels.Select((t, i) => (t, (Action)(() =>
            {
                _currentRate = rates[i];
                _host.SetRate(_currentRate);
                SaveRate();
                _speedBtn!.Text = SpeedLabel();   // v3.13 倍速钮同步显示实际倍率
                TaoUi.Toast(this, $"倍速: {_currentRate}x (已记住)");
            }))).ToArray());
        }

        /// <summary>播放暂停圆钮: 播放/暂停切换并同步图标; v3.22.4 状态统一走 UpdatePlaybackUi</summary>
        internal void TogglePauseBtn()
        {
            if (_host.IsPlaying) _host.Pause();
            else _host.Play();
            UpdatePlaybackUi();
        }

        /// <summary>更多菜单: 低频播放选项集中在这里, 控制条保持清爽; 卡片在更多钮上方右对齐唤起。
        /// v3.20.3: 效果预览卡片移除——改为顶栏透明文字状态 (用户反馈卡片占地方且看不懂)。</summary>
        internal void ShowMoreMenu()
        {
            string[] items =
            {
                $"循环播放: {(_host.LoopEnabled ? "开" : "关")}",
                $"自动旋转: {(AppSettings.Current.AutoRotate ? "开" : "关")}",
                $"画质增强（实验）: {(AppSettings.Current.AiEnhanceTier > 0 ? "开（自动）" : "关")}",
                $"画面比例: {new[] { "跟随片源", "16:9", "4:3" }[_aspectIdx]}",
                "字幕轨道",
                "音轨",
                "画中画",
            };
            TaoPopup.ShowMenu(this, _playerMoreBtn!, items.Select(t => (t, (Action)(() =>
            {
                if (t.StartsWith("循环播放")) { _host.LoopEnabled = !_host.LoopEnabled; TaoUi.Toast(this, _host.LoopEnabled ? "循环播放: 开" : "循环播放: 关"); }
                else if (t.StartsWith("自动旋转")) { AppSettings.Current.AutoRotate = !AppSettings.Current.AutoRotate; SaveSettingsSafe(); ApplyRotationMode(); TaoUi.Toast(this, AppSettings.Current.AutoRotate ? "自动旋转: 开 (陀螺仪接管, 全屏钮收起)" : "自动旋转: 关 (竖屏持稳, 全屏钮手动切)"); }
                else if (t.StartsWith("画质增强")) { ShowAiEnhanceDialog(); }
                else if (t.StartsWith("画面比例")) ShowAspectDialog();
                else if (t == "字幕轨道") ShowTrackDialog(true);
                else if (t == "音轨") ShowTrackDialog(false);
                else EnterPipMode();
            }))).ToArray(), belowLeft: true, title: "更多");   // v3.13 投屏/倍速升级为专用按钮, 不再占菜单
        }

        /// <summary>底栏中间状态小字 (v3.20.6): 增强状态如实上屏——关/未认证/处理中/生效中。
        /// 竖横屏同一套控制条, 都会显示。</summary>
        internal void UpdateAiStatusText()
        {
            if (_aiStatusFps == null || _aiStatusRes == null) return;
            var s = AppSettings.Current;
            string line1, line2;
            if (s.AiEnhanceTier <= 0)
            {
                line1 = "";
                line2 = "";
            }
            else if (!AuraVideoEngine.Certified)
            {
                line1 = "画质增强: 本机未认证";
                line2 = "按直出播放";
            }
            else if (!AuraVideoEngine.Current.HdrEnabled)
            {
                line1 = "画质增强: 已关";
                line2 = "";
            }
            else
            {
                var enh = AuraVideoEngine.Current.AiEnhancer;
                line1 = enh.Active ? $"AI 优化: {enh.Tier}" : "AI 优化: 待内核装载";
                line2 = $"引擎档位: {AuraVideoEngine.Current.Tier}";
            }
            _aiStatusFps.Text = line1;
            _aiStatusRes.Text = line2;
        }

        private bool _aiStatusTicker;   // 控制条可见时定时刷新状态字 (增强跑出规格/档位变化都能自动上屏)

        private void StartAiStatusTicker()
        {
            if (_aiStatusTicker) return;
            _aiStatusTicker = true;
            RunAiStatusTick();
        }

        private void RunAiStatusTick()
        {
            if (!_aiStatusTicker) return;
            try
            {
                if (_inPlayer && _controls != null && _controls.Visibility == ViewStates.Visible) UpdateAiStatusText();
            }
            catch (Exception ex) { AppLog.W($"状态字刷新失败: {ex.GetType().Name} {ex.Message}"); }
            _carrier?.PostDelayed(new Java.Lang.Runnable(RunAiStatusTick), 2000);
        }


        /// <summary>倍速钮文案: 正常速显示「倍速」, 非常速显示实际倍率</summary>
        private string SpeedLabel() => Math.Abs(_currentRate - 1f) < 0.01f ? "倍速" : $"{_currentRate:0.##}x";

        /// <summary>
        /// v3.17.0 用户定（2026-11-07）：播放页强行用满设备支持的最高帧率 + 走系统视频优化通道。
        /// ① preferredDisplayModeId 锁最高刷新显示模式；② Surface.setFrameRate(FIXED_SOURCE)
        /// 向系统声明视频内容（厂商视频画质增强/MEMC 类能力由此介入）；③ 持续性能模式避免长播降频。
        /// 三步各自兜底，任何一步失败不影响播放。
        /// </summary>
        private void ApplyDisplayBoost()
        {
            try
            {
                var attrs = Window!.Attributes!;
                float hz = 0;
                try
                {
                    // 反射取 getSupportedModes()（绑定差异，编译期不依赖；逐元素反射取刷新率与模式 id）
                    var display = WindowManager?.DefaultDisplay;
                    var modesObj = display?.Class?.GetMethod("getSupportedModes")?.Invoke(display, null);
                    if (modesObj != null)
                    {
                        int n = global::Java.Lang.Reflect.Array.GetLength(modesObj);
                        float bestHz = 0; int bestId = 0;
                        for (int i = 0; i < n; i++)
                        {
                            var m = global::Java.Lang.Reflect.Array.Get(modesObj, i);
                            if (m == null) continue;
                            try
                            {
                                var getHz = m.Class?.GetMethod("getRefreshRate");
                                var getId = m.Class?.GetMethod("getModeId");
                                if (getHz != null && getId != null)
                                {
                                    float r = (float)(global::Java.Lang.Float)getHz.Invoke(m, null)!;
                                    int id = (int)(global::Java.Lang.Integer)getId.Invoke(m, null)!;
                                    if (r > bestHz) { bestHz = r; bestId = id; }
                                }
                            }
                            catch (Exception ex) { AppLog.W($"[safe] 显示模式反射读取失败: {ex.Message}"); }
                        }
                        if (bestHz > 0)
                        {
                            hz = bestHz;
                            attrs.PreferredDisplayModeId = bestId;
                        }
                    }
                }
                catch (Exception ex) { AppLog.W($"[safe] 显示模式枚举失败: {ex.Message}"); }
                Window!.Attributes = attrs;          // 触发 relayout 生效
                Window.SetSustainedPerformanceMode(true);
                // 纹理载体无 Holder Surface, setFrameRate 通道跳过 (显示模式锁定不受影响, 系统优化照常介入)
            }
            catch (Exception ex) { AppLog.W($"[safe] 显示增强应用失败: {ex.Message}"); }
        }
        /// <summary>画面比例选择: 原片宽高比异常时手动纠正; 卡片列表</summary>
        private void ShowAspectDialog()
        {
            var names = new[] { "跟随片源", "16:9", "4:3" };
            var labels = names.Select((n, i) => (i == _aspectIdx ? "●  " : "○  ") + n).ToArray();
            TaoPopup.ShowListDialog(this, "画面比例", labels.Select((t, i) => (t, (Action)(() =>
            {
                _aspectIdx = i;
                _host.SetAspectRatio(i == 1 ? "16:9" : i == 2 ? "4:3" : null);
            }))).ToArray());
        }

        internal void ShowTrackDialog(bool subtitle)
        {
            var count = subtitle ? _host.SpuTrackCount : _host.AudioTrackCount;
            if (count <= 0) { TaoUi.Toast(this, subtitle ? "这个视频没有字幕轨道" : "这个视频没有多音轨"); return; }
            var labels = new string[count + 1];
            labels[0] = "关闭";
            for (int i = 0; i < count; i++) labels[i + 1] = $"轨道 {i}";
            TaoPopup.ShowListDialog(this, subtitle ? "字幕轨道" : "音轨", labels.Select((t, i) => (t, (Action)(() =>
            {
                if (subtitle) _host.SpuTrack = i - 1;
                else _host.AudioTrack = i - 1;
            }))).ToArray());
        }

        // ===== 投屏 =====

        private CastDevice? _lastCastDevice;
        private LanFileServer? _lanServer;
        private global::Android.Net.Wifi.WifiManager.MulticastLock? _mcastLock;

        /// <summary>组播需要 WiFi 组播锁, 否则部分路由器下搜不到电视</summary>
        private void AcquireMulticastLock()
        {
            try
            {
                if (_mcastLock != null) return;
                var wifi = (global::Android.Net.Wifi.WifiManager)GetSystemService(WifiService)!;
                _mcastLock = wifi.CreateMulticastLock("taoplay-cast");
                if (_mcastLock == null) return;
                _mcastLock.SetReferenceCounted(false);
                _mcastLock.Acquire();
            }
            catch (Exception ex) { AppLog.W($"[safe] 组播锁获取失败: {ex.Message}"); }
        }

        /// <summary>投屏: 搜设备 -> 选一台 -> 把当前播放地址原样递给电视 (4K 等高码率不经过手机, 画质无损)</summary>
        private async void ShowCastDialog()
        {
            var path = _host.CurrentPath;
            if (string.IsNullOrEmpty(path))
            {
                TaoUi.Toast(this, "先播放一个视频再投屏");
                return;
            }
            TaoUi.Toast(this, "搜索电视/盒子里… (需与手机同一 Wi-Fi)");
            AcquireMulticastLock();
            var devices = await CastService.DiscoverAsync();
            if (devices.Count == 0)
            {
                TaoPopup.ShowMessage(this, "没有找到可投屏设备",
                    "请检查这两点:\n1. 电视支持投屏 (DLNA), 且已在设置里打开「DLNA/多屏互动」;\n2. 电视和手机连的是同一个 Wi-Fi。\n弄好后点「更多 → 投屏」重试。",
                    new (string, Action?, bool)[] { ("知道了", null, false) });
                return;
            }
            TaoPopup.ShowListDialog(this, "投屏到",
                devices.Select((x, i) => (x.Name, (Action)(() => CastTo(devices[i])))).ToArray());
        }

        private async void CastTo(CastDevice device)
        {
            var path = _host.CurrentPath;
            if (string.IsNullOrEmpty(path)) return;
            string url;
            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = path; // 网络地址原样直传
            }
            else
            {
                // 本地文件: 临时开个局域网服务给电视拉流
                try
                {
                    _lanServer?.Dispose();
                    _lanServer = new LanFileServer(path);
                    _lanServer.Start();
                    url = _lanServer.LanUrl;
                }
                catch (Exception ex)
                {
                    TaoUi.Toast(this, "投屏没成: " + ex.Message);
                    return;
                }
            }
            var ok = await CastService.CastAsync(device, url, System.IO.Path.GetFileName(path));
            if (ok)
            {
                _lastCastDevice = device;
                _host.Pause(); // 手机端暂停, 电视端接管
                RunOnUiThread(() => TaoUi.Toast(this, $"已投屏到 {device.Name}, 电视上正在播放", long_: true));
            }
            else
            {
                TaoUi.Toast(this, $"投屏到 {device.Name} 没成功, 可以重启电视的投屏功能再试一次", long_: true);
            }
        }
    }
}
