using System;
using System.Collections.Generic;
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
            // v24 ① (老板令「浅色留白跟主题」): 留白区跟主题底色——墨夜纯黑, 水墨/天青用各主题浅底;
            // 操作条靠描边+明度差保边界 (见 BarBg)。
            _playerPanel.SetBackgroundColor(TaoTheme.Cur.Id == 2 ? Color.Black : TaoTheme.Bg);
            // 画面载体: 自写纹理视图——SurfaceView 退后台整层回收, 回前台重建时序在真机
            // 出现画面缩成贴底横条; TextureView 是普通视图层, 退后台不销毁, 回前台画面原样保留。
            _carrier = new PlaybackCarrier(this, _host);
            _playerPanel.AddView(_carrier, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

            // v25.1 (老板真机反馈「列表页无法唤起」): Android 10+ 系统边缘返回手势把贴边滑动抢走,
            // 左缘呼抽屉/左右环带亮度音量全够不着——按 TaoLive vc183 同款申报排除区:
            // 只盖左右各 28dp 系统手势区 (约 24dp+余量), 高度 ≤200dp 垂直居中; 转屏/布局变化后重算。
            _playerPanel.LayoutChange += (s, e) => ApplyGestureExclusion();
            ApplyGestureExclusion();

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

            // v20 居中手势提示: 灵动岛式胶囊 (TaoLive 同款皮)——底全透明+描边, 包住摄像头孔,
            // 孔上无字; v22 落位时按方向转排: 竖屏文字分列孔左右, 横屏转竖胶囊文字分列孔上下;
            // v25 (老板令「浅色配深色、深色配浅色」): 描边与文字跟主题对比——浅色主题深描边深字,
            // 墨夜白描边白字; 投影反色跟主题 (浅色白高光/墨夜深投影), 画面任意亮度都可读
            _gestureHint = new LinearLayout(this) { Orientation = Orientation.Horizontal, Visibility = ViewStates.Gone };
            _gestureHint.SetGravity(GravityFlags.CenterVertical);
            var hintBg = new GradientDrawable();
            hintBg.SetColor(Color.Transparent);
            hintBg.SetStroke(Math.Max(1, TaoUi.Dp(this, 1)),
                TaoTheme.Cur.Id == 2 ? Color.Argb(160, 255, 255, 255) : Color.Argb(150, 30, 34, 36));
            hintBg.SetCornerRadius(TaoUi.Dp(this, 999));
            _gestureHint.Background = hintBg;
            _gestureHint.SetPadding(TaoUi.Dp(this, 14), TaoUi.Dp(this, 6), TaoUi.Dp(this, 14), TaoUi.Dp(this, 6));
            _gestureBalL = new View(this);   // 左平衡占位: 左右段高度差补这边, 孔恒居胶囊正中
            _gestureHint.AddView(_gestureBalL, new LinearLayout.LayoutParams(0, 1));
            var hintShadow = TaoTheme.Cur.Id == 2 ? Color.Argb(140, 0, 0, 0) : Color.Argb(140, 255, 255, 255);
            _gestureHintL = new TextView(this) { TextSize = TaoUi.Sp(this, 15) };
            _gestureHintL.SetTextColor(PlayerText());
            _gestureHintL.SetShadowLayer(TaoUi.Dp(this, 2), 0, TaoUi.Dp(this, 1), hintShadow);
            _gestureHintL.SetMaxLines(1);
            _gestureHint.AddView(_gestureHintL, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            _gestureGap = new View(this);    // 孔位空档: 宽=孔径, 孔上无字
            _gestureHint.AddView(_gestureGap, new LinearLayout.LayoutParams(1, 1));
            _gestureHintR = new TextView(this) { TextSize = TaoUi.Sp(this, 15) };
            _gestureHintR.SetTextColor(PlayerText());
            _gestureHintR.SetShadowLayer(TaoUi.Dp(this, 2), 0, TaoUi.Dp(this, 1), hintShadow);
            _gestureHintR.SetMaxLines(1);
            _gestureHint.AddView(_gestureHintR, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            _gestureBalR = new View(this);   // 右平衡占位
            _gestureHint.AddView(_gestureBalR, new LinearLayout.LayoutParams(0, 1));
            _playerPanel.AddView(_gestureHint, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));

            // v20 亮度/音量竖条指示 (TaoLive 同款): 半透明轨道+亮白填充+单色图标, 左亮右音, 跟手
            BuildHudBar(isBright: true);
            BuildHudBar(isBright: false);

            // v3.13 顶部控制行 (对照参考图, 竖横屏同布局):
            // 左上 返回+文件名; 右上 投屏+更多 —— 统一 40dp 正圆玻璃钮
            var topBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            topBar.SetGravity(GravityFlags.CenterVertical);
            // v3.22.4 (老板口径): 顶部按钮组上下留白对称——按钮离状态栏的距离=离菜单底线的距离,
            // 按钮在栏内垂直居中, 挖孔屏随状态栏高度自然让位, 视觉不挤不贴
            // v20 对称整改: 竖屏保留避让 (上=状态栏+8), 横屏全屏后上下取等 (系统报的状态栏高度
            // 不随沉浸归零, 原口径把横屏内容压向下方=老板实锤「横屏顶栏不居中」根因)
            // v24 ⑪ (老板令「顶栏边距+钮距全部以底栏为准」): 左右内距 12→20dp 对齐底栏; 返回钮加 6dp 左距
            // (左缘 26dp=底栏首钮 20+6); 右侧钮距 6→16dp 对齐底行 (底行钮距 6+10=16dp)。
            topBar.SetPadding(TaoUi.Dp(this, 20), TaoUi.StatusBarHeight(this) + TaoUi.Dp(this, 8), TaoUi.Dp(this, 20), TaoUi.Dp(this, 8));
            // v21 (老板实锤「横屏顶栏遮系统状态」): 不再赌沉浸式 inset 归零, 挂系统 inset 监听动态落 padding——
            // 状态栏 inset>0 时 top=inset+8dp, inset=0 (真沉浸) 时 top=8dp, bottom=8dp 上下对称; 左右 12dp 不变。
            // 监听器存字段防 GC (匿名监听器被回收后 inset 变化不再回调)。
            _topBarInsetsListener = new TopBarInsetsListener(this);
            topBar.SetOnApplyWindowInsetsListener(_topBarInsetsListener);
            _backBtn = TaoUi.MakeGlassBtn(this, IconKind.Back, 12, () => { _host.Stop(); ShowPlayer(false); });   // v22: 老板澄清口径——全部取原尺寸 2/3 (40→27, 图标 18→12)
            // v24 ⑪: 左缘 26dp (20 内距+6 左距) 对齐底栏首钮
            topBar.AddView(_backBtn, new LinearLayout.LayoutParams(TaoUi.Dp(this, 27), TaoUi.Dp(this, 27)) { LeftMargin = TaoUi.Dp(this, 6) });
            _title = new TextView(this) { Text = "", TextSize = TaoUi.Sp(this, 15) };
            // v21 (老板实锤「操作栏文字与按钮中心点对齐」): 原文字顶在 40dp 行框上沿, 比按钮中心线高约 9dp
            // (截图逐像素: 标题文字中心 y=34.5, 返回钮圆心 y=48.5); 行内 Gravity 垂直居中 + 行高随按钮尺寸走。
            _title.Gravity = GravityFlags.CenterVertical;
            // v20: 超长文件名跑马灯循环滚动, 不截断; 文字行 27dp 与两侧钮中心线对齐
            _title.SetSingleLine(true);
            _title.Ellipsize = global::Android.Text.TextUtils.TruncateAt.Marquee;
            _title.SetMarqueeRepeatLimit(-1);
            _title.Selected = true;
            _title.SetTextColor(PlayerText());
            _title.SetPadding(TaoUi.Dp(this, 10), 0, TaoUi.Dp(this, 10), 0);
            // 标题行高 27dp 垂直居中: 文字正对两侧钮的中心线
            topBar.AddView(_title, new LinearLayout.LayoutParams(0, TaoUi.Dp(this, 27), 1f) { Gravity = GravityFlags.CenterVertical });
            _castBtn = TaoUi.MakeGlassBtn(this, IconKind.Cast, 12, ShowCastDialog);   // v3.13 投屏升级为顶栏直达; v22 取原尺寸 2/3
            topBar.AddView(_castBtn, TaoUi.Dp(this, 27), TaoUi.Dp(this, 27));

            // v24 ⑦ (老板令「锁屏和设置互换」): 右侧顺序改 投屏→锁屏→更多; v24 ⑪: 钮距 16dp 对齐底行
            _lockBtn = TaoUi.MakeGlassBtn(this, IconKind.Lock, 12, ToggleLock);   // v22: 取原尺寸 2/3
            topBar.AddView(_lockBtn, new LinearLayout.LayoutParams(TaoUi.Dp(this, 27), TaoUi.Dp(this, 27)) { LeftMargin = TaoUi.Dp(this, 16) });

            _playerMoreBtn = TaoUi.MakeGlassBtn(this, IconKind.More, 12, ShowMoreMenu);
            topBar.AddView(_playerMoreBtn, new LinearLayout.LayoutParams(TaoUi.Dp(this, 27), TaoUi.Dp(this, 27)) { LeftMargin = TaoUi.Dp(this, 16) });

            // v3.20.5 状态文字迁至底栏中间区, 顶栏恢复单行; 状态条随控制条整体显隐, 无独立底栏
            topBar.Background = BarBg();   // v24 ①: 玻璃条+主题描边
            _playerTopBar = topBar;
            _playerPanel.AddView(topBar, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top));

            // v3.22.4 中央播放浮钮: 暂停态亮在画面正中, 播放态消失 (按钮只反映真实状态)
            // v24 ⑥: 播放/暂停+解锁键走主题调深玻璃底+深描边+白图标 (最高对比度, 老板令)
            _centerPlayBtn = TaoUi.MakeGlassBtn(this, IconKind.Play, 17, TogglePauseBtn, darkGlass: true);   // v22: 取原尺寸 2/3 (64→43, 图标 26→17)
            _centerPlayBtn.Visibility = ViewStates.Gone;
            _playerPanel.AddView(_centerPlayBtn, new FrameLayout.LayoutParams(TaoUi.Dp(this, 43), TaoUi.Dp(this, 43), GravityFlags.Center));

            // 锁定后的解锁按钮: v3.22.4 按老板全盘设计改中央——锁定时点屏幕只在画面正中短暂亮解锁键, 2.5 秒无操作自动消失
            _unlockBtn = TaoUi.MakeGlassBtn(this, IconKind.LockOpen, 12, ToggleLock, darkGlass: true);   // v22: 取原尺寸 2/3
            _unlockBtn.Visibility = ViewStates.Gone;

            // 底部控制条
            var controls = new LinearLayout(this) { Orientation = Orientation.Vertical };
            _controls = controls;
            controls.Background = BarBg(150, lineOnTop: true);   // v25: 底栏贴屏幕下/左右缘, 只描上缘
            // v20 对称整改: 上下留白取等 (原上 8 下 12, 内容整体偏上)
            controls.SetPadding(TaoUi.Dp(this, 20), TaoUi.Dp(this, 12), TaoUi.Dp(this, 20), TaoUi.Dp(this, 12));

            _playerStatus = new TextView(this) { TextSize = TaoUi.Sp(this, 13), Visibility = ViewStates.Gone };
            _playerStatus.SetTextColor(PlayerTextSub());
            controls.AddView(_playerStatus, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            _seek = new SeekBar(this);
            _seek.Max = 1000;
            // v25.1 (老板真机反馈「进度条的条都看不见了」): 系统默认进度条配色跟 Material 深色主题走,
            // 浅色玻璃条上白轨道隐身——显式跟主题: 填充与拇指=强调色, 轨道=深浅对比档, 三主题都可见。
            _seek.ProgressTintList = Android.Content.Res.ColorStateList.ValueOf(TaoTheme.Accent);
            _seek.ThumbTintList = Android.Content.Res.ColorStateList.ValueOf(TaoTheme.Accent);
            _seek.ProgressBackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(
                TaoTheme.Cur.Id == 2 ? Color.Argb(150, 255, 255, 255) : Color.Argb(150, 30, 34, 36));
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
            _timeCur = new TextView(this) { Text = "00:00", TextSize = TaoUi.Sp(this, 12) };
            _timeCur.SetTextColor(PlayerTextSub());
            seekRow.AddView(_timeCur, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            seekRow.AddView(_seek, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
            { LeftMargin = TaoUi.Dp(this, 6), RightMargin = TaoUi.Dp(this, 6) });
            _timeDur = new TextView(this) { Text = "00:00", TextSize = TaoUi.Sp(this, 12) };
            _timeDur.SetTextColor(PlayerTextSub());
            seekRow.AddView(_timeDur, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            _fullscreenBtn = TaoUi.MakeGlassBtn(this, _fullscreen ? IconKind.FullscreenExit : IconKind.Fullscreen, 12, ToggleFullscreen);   // v22: 取原尺寸 2/3
            seekRow.AddView(_fullscreenBtn, new LinearLayout.LayoutParams(TaoUi.Dp(this, 27), TaoUi.Dp(this, 27)) { LeftMargin = TaoUi.Dp(this, 6) });
            _fullscreenBtn.Visibility = AppSettings.Current.AutoRotate ? ViewStates.Gone : ViewStates.Visible; // v3.12 自动旋转开=全屏钮收起
            controls.AddView(seekRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            // v3.13 底行 (对照参考图): 上一集/播放暂停/下一集 靠左, 倍速 靠右 —— 统一 40dp 正圆钮, 整块可点
            var bottomRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            bottomRow.SetGravity(GravityFlags.CenterVertical);
            void Mk(IconKind kind, Action click)
            {
                var b = TaoUi.MakeGlassBtn(this, kind, 12, click);   // v22: 取原尺寸 2/3
                var lp = new LinearLayout.LayoutParams(TaoUi.Dp(this, 27), TaoUi.Dp(this, 27));
                lp.LeftMargin = TaoUi.Dp(this, 6);
                lp.RightMargin = TaoUi.Dp(this, 6);
                bottomRow.AddView(b, lp);
            }
            Mk(IconKind.Prev, () => _host.PlayPrevious());
            _pauseBtn = TaoUi.MakeGlassBtn(this, IconKind.Pause, 13, TogglePauseBtn);   // v22: 取原尺寸 2/3 (图标 20→13)
            bottomRow.AddView(_pauseBtn, new LinearLayout.LayoutParams(TaoUi.Dp(this, 27), TaoUi.Dp(this, 27)) { LeftMargin = TaoUi.Dp(this, 10), RightMargin = TaoUi.Dp(this, 10) });
            Mk(IconKind.Next, () => _host.PlayNext());
            // v3.20.7 状态字不在画面中间晃, 紧挨左侧三个按钮靠左; 上下两行小字垂直居中
            var midStatus = new LinearLayout(this) { Orientation = Orientation.Vertical };
            midStatus.SetGravity(GravityFlags.CenterVertical | GravityFlags.Left);
            _aiStatusFps = new TextView(this) { Text = "", TextSize = TaoUi.Sp(this, 11), Gravity = GravityFlags.Left };
            _aiStatusFps.SetMaxLines(1);
            _aiStatusFps.SetTextColor(PlayerText());
            _aiStatusFps.Alpha = 0.85f;
            midStatus.AddView(_aiStatusFps, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            _aiStatusRes = new TextView(this) { Text = "", TextSize = TaoUi.Sp(this, 11), Gravity = GravityFlags.Left };
            _aiStatusRes.SetMaxLines(1);
            _aiStatusRes.SetTextColor(PlayerText());
            _aiStatusRes.Alpha = 0.85f;
            midStatus.AddView(_aiStatusRes, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            bottomRow.AddView(midStatus, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f) { LeftMargin = TaoUi.Dp(this, 6), RightMargin = TaoUi.Dp(this, 6) });
            _speedBtn = new TextView(this) { Text = SpeedLabel(), TextSize = TaoUi.Sp(this, 15), Gravity = GravityFlags.Center };
            _speedBtn.SetTextColor(PlayerText());
            // v20 对称整改: 右内距 10→6, 倍速文字距右缘 26dp 与左组按钮距左缘对齐
            _speedBtn.SetPadding(TaoUi.Dp(this, 10), 0, TaoUi.Dp(this, 6), 0);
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
            _playerPanel.AddView(_unlockBtn, new FrameLayout.LayoutParams(TaoUi.Dp(this, 37), TaoUi.Dp(this, 37), GravityFlags.Center));   // v22: 取原尺寸 2/3 (56→37)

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

        /// <summary>构建拖动预览浮层: 预览图 + 时间, 主题调深玻璃底+深描边 (v24 ⑫ 老板令「跟主题统一」), 默认隐藏</summary>
        private void BuildSeekPreview()
        {
            var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
            panel.SetGravity(GravityFlags.Center);
            var bg = new GradientDrawable();
            bg.SetCornerRadius(TaoUi.Dp(this, 10));
            bg.SetColor(FunctionalColors.DarkGlassFill());   // v24 ⑫: 跟主题深玻璃, 不再恒定黑
            bg.SetStroke(Math.Max(1, TaoUi.Dp(this, 1)), FunctionalColors.DarkGlassStroke());
            panel.Background = bg;
            panel.SetPadding(TaoUi.Dp(this, 5), TaoUi.Dp(this, 5), TaoUi.Dp(this, 5), TaoUi.Dp(this, 5));
            panel.Visibility = ViewStates.Gone;

            var img = new ImageView(this);
            img.SetScaleType(ImageView.ScaleType.FitCenter);
            img.SetBackgroundColor(Color.Black);   // 黑底: 预览图等比居中, 不拉伸填满
            panel.AddView(img, new LinearLayout.LayoutParams(TaoUi.Dp(this, 160), TaoUi.Dp(this, 90)));

            var time = new TextView(this) { TextSize = TaoUi.Sp(this, 13), Gravity = GravityFlags.Center };
            time.SetTextColor(PlayerText());   // v25: 卡片底跟主题 (浅玻璃/深玻璃), 文字跟底深浅自适应, 不再恒白
            panel.AddView(time, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            { TopMargin = TaoUi.Dp(this, 2) });

            _seekPreview = panel;
            _seekPrevImg = img;
            _seekPrevTime = time;
        }

        /// <summary>拖动中: 更新时间文本, 秒级缓存命中即贴图; 未命中按 200ms 节流后台抽帧。
        /// 路径失效只显时间不出图。v24 ⑫: 卡片横向跟手——贴着拖动位置移动, 近屏缘收住不出界。</summary>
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
            PositionSeekPreview();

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

        /// <summary>v24 ⑫: 预览卡片横向跟手——按进度条拇指位置换算卡片中心, 贴手指移动; 近屏缘收住不出界。</summary>
        private void PositionSeekPreview()
        {
            if (_seekPreview == null || _seek == null || _playerPanel == null) return;
            var lp = (FrameLayout.LayoutParams)_seekPreview.LayoutParameters!;
            if (lp.Gravity != (GravityFlags.Bottom | GravityFlags.Left))
            {
                lp.Gravity = GravityFlags.Bottom | GravityFlags.Left;   // 改左锚定, 横向用 LeftMargin 跟手
            }
            // 进度条相对面板的横向原点: seek 行内偏移 + 行在 controls 内偏移 + controls 在面板内偏移
            float seekLeft = _seek.GetX();
            if (_seek.Parent is View seekRow) seekLeft += seekRow.GetX();
            if (_controls != null) seekLeft += _controls.GetX();
            // 拇指中心: 可用轨道宽 = 条宽 - 两端 thumb 让位, 按进度比例落点
            float frac = _seek.Max <= 0 ? 0 : (float)_seek.Progress / _seek.Max;
            int barW = Math.Max(_seek.Width, 1);
            int thumbOffset = 0;
            try { thumbOffset = _seek.ThumbOffset; } catch { }
            int usable = Math.Max(barW - thumbOffset * 2, 1);
            int thumbX = (int)(seekLeft + thumbOffset + frac * usable);
            int cardW = _seekPreview.Width > 0 ? _seekPreview.Width : TaoUi.Dp(this, 170);
            int margin = TaoUi.Dp(this, 8);
            int x = Math.Clamp(thumbX - cardW / 2, margin, Math.Max(_playerPanel.Width - cardW - margin, margin));
            if (lp.LeftMargin != x) { lp.LeftMargin = x; _seekPreview.LayoutParameters = lp; }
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

        /// <summary>播放页压暗底 (视频上的浮层); v23 (老板令「玻璃跟主题、字跟玻璃」) 跟主题——浅象浅条配深字, 墨夜黑条配浅字</summary>
        private static Color Scrim(int alpha = 120)
            => TaoTheme.Cur.Id == 2 ? Color.Argb(alpha, 0, 0, 0) : Color.Argb(alpha, 255, 255, 255);

        /// <summary>v24 ①: 操作条底=主题玻璃+细描边——浅色留白后靠描边+明度差保边界, 墨夜维持原观感。
        /// v25 (老板令「条到屏幕边缘, 只描不连接屏幕的边」): 顶栏只描下缘、底栏只描上缘, 不再四边全框。</summary>
        private Drawable BarBg(int alpha = 120, bool lineOnTop = false)
            => new BarDrawable(Scrim(alpha), FunctionalColors.GlassStroke(), lineOnTop, TaoUi.Density(this));

        /// <summary>操作条自绘底: 全区 Scrim + 内侧单边 1dp 描边线 (Canvas 直画, 不用四边框 GradientDrawable)。</summary>
        private sealed class BarDrawable : Drawable
        {
            private readonly Color _scrim, _line;
            private readonly bool _lineOnTop;
            private readonly float _density;
            public BarDrawable(Color scrim, Color line, bool lineOnTop, float density)
            { _scrim = scrim; _line = line; _lineOnTop = lineOnTop; _density = density; }

            public override void Draw(Canvas canvas)
            {
                var b = Bounds;
                using var p = new Paint { Color = _scrim };
                canvas.DrawRect(b, p);
                float lh = Math.Max(1f, _density);
                using var pl = new Paint { Color = _line };
                canvas.DrawRect(b.Left, _lineOnTop ? b.Top : b.Bottom - lh,
                                b.Right, _lineOnTop ? b.Top + lh : b.Bottom, pl);
            }
            public override void SetAlpha(int alpha) { }
            public override void SetColorFilter(ColorFilter? colorFilter) { }
            public override int Opacity => (int)Android.Graphics.Format.Translucent;
        }

        /// <summary>播放页浮层主文字 (v23): 跟压暗条深浅黑白自适应——墨夜黑条配浅字, 浅象白条配墨字。</summary>
        private static Color PlayerText() => TaoTheme.Cur.Id == 2
            ? Color.Argb(255, 235, 235, 235)
            : Color.Argb(255, 30, 34, 36);

        /// <summary>播放页浮层次文字 (v23): 同主文字口径随条深浅。</summary>
        private static Color PlayerTextSub() => TaoTheme.Cur.Id == 2
            ? Color.Argb(255, 170, 170, 170)
            : Color.Argb(255, 90, 98, 102);

        // ================= 播放页切换 =================

        /// <summary>v3.12 旋转模式统一出口: 全屏必横屏; 非全屏按「自动旋转」设置, 开=陀螺仪接管(全屏钮收起), 关=竖屏持稳(全屏钮手动切)</summary>
        private void ApplyRotationMode()
        {
            RequestedOrientation = _fullscreen
                ? ScreenOrientation.SensorLandscape
                : (AppSettings.Current.AutoRotate ? ScreenOrientation.FullSensor : ScreenOrientation.Portrait);
            if (_fullscreenBtn != null)
                _fullscreenBtn.Visibility = AppSettings.Current.AutoRotate ? ViewStates.Gone : ViewStates.Visible;
            UpdateTopBarInsets();   // v20: 转屏/全屏切换重算顶栏留白 (横屏上下取等)
            ApplyPlayerImmersive();   // v25.2: 横屏播放页一律沉浸, 转屏/全屏切换即时落
        }

        // v25.2 (老板令「横屏播放页一律沉浸」): 横屏播放页一律隐藏状态栏 (沉浸), 退出回主页交还——
        // 与手动全屏口径合并, 自动旋转进横屏不再出现状态栏照显、顶栏被压、画面被压。
        private void ApplyPlayerImmersive()
        {
            try
            {
                bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
                if (_inPlayer && landscape)
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(30))
                        Window!.InsetsController?.Hide(Android.Views.WindowInsets.Type.StatusBars());
                    else
#pragma warning disable CS0618 // API 30 以下沉浸式唯一通道; 30+ 由系统按 flags 兼容处理
                        Window!.DecorView!.SystemUiVisibility = (StatusBarVisibility)(SystemUiFlags.ImmersiveSticky | SystemUiFlags.HideNavigation);
#pragma warning restore CS0618
                }
                else
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(30))
                        Window!.InsetsController?.Show(Android.Views.WindowInsets.Type.StatusBars());
                    else
#pragma warning disable CS0618
                        Window!.DecorView!.SystemUiVisibility = StatusBarVisibility.Visible;
#pragma warning restore CS0618
                }
            }
            catch (Exception ex) { AppLog.W($"[safe] 沉浸状态栏切换失败: {ex.Message}"); }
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
                UpdateTopBarInsets();   // v20: 进播放页按当前方向落顶栏留白
                var cur = _host.CurrentPath;
                _title.Text = cur == null ? "" : System.IO.Path.GetFileName(cur);
                // v3.11 修「有声音没画面」: 面板刚显示出来, 等布局落定后把画面出口重挂一次
                _carrier.Post(() => _host.ReattachVideoView());
            }
            else
            {
                try { Window?.SetSustainedPerformanceMode(false); }   // 离开播放页交还持续性能模式, 不许一直占着 (N6)
                catch (Exception ex) { AppLog.W($"[safe] 持续性能模式关闭失败: {ex.Message}"); }
                RestoreSystemBrightness();   // v23 (老板令): 退出播放把亮度交还系统, 不锁在调过的值
                // 回主页固定竖屏 (修复: 全屏横屏播放时点主页, 主页也横着显示)
                RequestedOrientation = ScreenOrientation.Portrait;
                ApplyPlayerImmersive();   // v25.2: 退出播放页交还状态栏 (横屏沉浸的对称收口)
                if (_locked) { _locked = false; if (_unlockBtn != null) _unlockBtn.Visibility = ViewStates.Gone; }
                // 投屏用的局域网拉流服务随播放页退出释放, 不留常驻监听 (N7)
                try { _lanServer?.Dispose(); } catch (Exception ex) { AppLog.W($"[safe] 投屏服务释放失败: {ex.Message}"); }
                _lanServer = null;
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

        /// <summary>v25.1: 系统边缘返回手势排除区 (TaoLive vc183 同款)——左右各 28dp 窄条, 高度 ≤200dp 垂直居中;
        /// API 29 以下无手势导航直接跳过。不铺满 20% 边带, 边带其余区域系统本来就不抢。</summary>
        private void ApplyGestureExclusion()
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(29)) return;
            try
            {
                var dm = Resources!.DisplayMetrics!;
                int w = dm.WidthPixels, h = dm.HeightPixels;
                int exclH = Math.Min(h, (int)(200 * dm.Density));
                int top = (h - exclH) / 2;
                int edgeW = (int)(28 * dm.Density);
                _playerPanel.SystemGestureExclusionRects = new List<Rect>
                {
                    new Rect(0, top, edgeW, top + exclH),
                    new Rect(w - edgeW, top, w, top + exclH),
                };
            }
            catch (Exception ex) { AppLog.W($"[safe] 手势排除区申报失败: {ex.Message}"); }
        }

        internal void GestureDown(MotionEvent e)
        {
            if (_locked) return;
            _gLastX = e.GetX(); _gLastY = e.GetY();
            _gMode = 0; _gSeekMs = 0; _gEdgeFired = false;   // v23 四边区: 边缘动作一次一发, 新手势重置
            _gLiveSeekLastMs = -100000; _gLiveSeekTarget = long.MinValue;   // v24 ⑤: 实时跟手状态复位
        }

        internal void GestureScroll(MotionEvent? e1, MotionEvent? e2, float dx, float dy)
        {
            if (_locked || e1 == null || e2 == null) return;
            var w = Math.Max(_playerPanel.Width, 1);
            var h = Math.Max(_playerPanel.Height, 1);
            var totalDx = e2.GetX() - _gLastX;
            var totalDy = e2.GetY() - _gLastY;
            if (_gMode == 0)
            {
                // v23 四边区 (TaoLive vc183 同款, 老板 2026-12-06 令「参考 TaoLive 画面区四边区」):
                // 四边各留 20% 等比——快进快退只在中央 60%×60% 起手; 左右 20% 环带=左亮右音 (上下滑);
                // 右缘左滑=横屏退全屏 (锁定不退, 与返回键同口径); 左缘右滑=抽屉开关 (横竖屏统一, v24 ④)。
                // v24 ②: 判定矛盾条件去掉——音量/亮度只在对应模式内生效 (见下方 else if 守卫), 杜绝随手一拖音量被乱写。
                float insetX = w * GInsetRatio, insetY = h * GInsetRatio;
                bool fromLeftBand = e1.GetX() < insetX;
                bool fromRightBand = e1.GetX() >= w - insetX;
                bool inCenterX = e1.GetX() >= insetX && e1.GetX() < w - insetX;
                bool inCenterY = e1.GetY() >= insetY && e1.GetY() < h - insetY;
                bool horiz = Math.Abs(totalDx) > Math.Abs(totalDy);
                if (horiz)
                {
                    const float edgeSwipeDp = 96f;
                    // 右缘左滑: 优先边缘动作 (横屏退全屏), 一次一发; v24 ④: 竖屏右缘不再呼抽屉 (抽屉改左缘)
                    if (fromRightBand && totalDx < 0 && Math.Abs(totalDx) > TaoUi.Dp(this, edgeSwipeDp) && !_gEdgeFired)
                    {
                        _gEdgeFired = true;
                        if (_fullscreen)
                        {
                            if (!_locked) { _fullscreen = false; ApplyRotationMode(); ShowHint("退出 全屏"); }
                        }
                    }
                    // v24 ④ (老板令「抽屉改左缘往右滑, 横竖屏统一, 开着=收起」)
                    else if (fromLeftBand && totalDx > 0 && Math.Abs(totalDx) > TaoUi.Dp(this, edgeSwipeDp) && !_gEdgeFired)
                    {
                        _gEdgeFired = true;
                        if (_drawerShown) HideDrawerList(); else ShowDrawerList();
                    }
                    // v24 ⑤ (老板令「去掉死区实时跟手」): 门槛 96→12dp, 过小门槛即进快进模式;
                    // 边缘动作仍保留 96dp 防误触, 两不耽误。
                    else if (inCenterX && inCenterY && Math.Abs(totalDx) > TaoUi.Dp(this, 12f))
                    {
                        _gMode = 1;   // 中央区横向: 快进/快退 (一屏宽≈2分钟)
                    }
                }
                else if (Math.Abs(totalDy) > TaoUi.Dp(this, 8f))
                {
                    // v25.1 修真机「亮度音量都没用」: 原条件多带了 inCenterX——左右环带与中央区互斥, 恒假,
                    // 亮度/音量模式永远进不去; 环带上下滑只看左右带+纵向位移 (TaoLive vc183 同款口径)。
                    if (fromLeftBand) _gMode = 2;
                    else if (fromRightBand) _gMode = 3;
                }
                if (_gMode == 2)
                {
                    // v20: 入模同步当前实际亮度, 起手不跳变 (TaoLive 同款)
                    var attr = Window!.Attributes!;
                    _gBrightStart = attr.ScreenBrightness < 0 ? 0.5f : attr.ScreenBrightness;
                }
                if (_gMode == 3)
                {
                    // v20: 入模记起点音量档, 绝对映射不跳变 (TaoLive 同款)
                    var am = (global::Android.Media.AudioManager)GetSystemService(AudioService)!;
                    _gVolStart = _gVolLast = am.GetStreamVolume(global::Android.Media.Stream.Music);
                }
            }

            if (_gMode == 1)          // 水平滑动: 快进/快退 (v3.16 参考手机预装播放器口径: 一屏宽≈2分钟)
            {
                const float span = 120000f;
                _gSeekMs = (long)(totalDx / w * span);
                ShowHint((_gSeekMs >= 0 ? "快进 " : "快退 ") + FormatMs(Math.Abs(_gSeekMs)));
                // v24 ⑤: 实时跟手——250ms 节流跳转 (自建解码管线跟不上高频 seek), 松手以最后位置为准
                var target = Math.Max(0, _lastPosMs + _gSeekMs);
                var now = System.Environment.TickCount64;
                if (now - _gLiveSeekLastMs > 250 && target != _gLiveSeekTarget)
                {
                    _gLiveSeekLastMs = now;
                    _gLiveSeekTarget = target;
                    _host.SeekTo(target);
                }
            }
            else if (_gMode == 2)     // 左侧上下滑: 亮度 (v20 行程式: 整屏高=全行程, 灵敏度100, 绝对映射)
            {
                float travel = (_gLastY - e2.GetY()) / h;   // 上滑增亮, 行程按整屏高 (横竖屏同口径, 老板拍板A)
                var nb = Math.Clamp(_gBrightStart + travel, 0.01f, 1f);
                var attr = Window!.Attributes!;
                if (Math.Abs(nb - attr.ScreenBrightness) >= 0.005f)   // 变化够大才写窗口, 高频重排是偶发卡帧嫌疑
                {
                    attr.ScreenBrightness = nb;
                    Window.Attributes = attr;
                }
                ShowHudBar(isBright: true, nb);
            }
            else if (_gMode == 3)     // 右侧上下滑: 音量 (v20 行程式: 起点档+行程比例×满档, 绝对映射)
            // v24 ②: 守卫——只有进了音量模式才动音量, 未判定前不再落进本支 (原 else 连 mode=0 也执行=音量乱写根因)
            {
                var am = (global::Android.Media.AudioManager)GetSystemService(AudioService)!;
                int max = am.GetStreamMaxVolume(global::Android.Media.Stream.Music);
                float travel = (_gLastY - e2.GetY()) / h;
                int idx = Math.Clamp((int)Math.Round(_gVolStart + travel * max), 0, max);
                if (idx != _gVolLast)
                {
                    _gVolLast = idx;
                    // v20: 静默设值 (原 ShowUi 弹系统音量条, 与自绘竖条打架也是卡帧嫌疑)
                    am.SetStreamVolume(global::Android.Media.Stream.Music, idx, (global::Android.Media.VolumeNotificationFlags)0);
                }
                ShowHudBar(isBright: false, max <= 0 ? 0 : (float)idx / max);
            }
        }

        internal void FinishGesture()
        {
            if (_gMode == 1 && _gSeekMs != 0)
            {
                var target = Math.Max(0, _lastPosMs + _gSeekMs);
                if (target != _gLiveSeekTarget) _host.SeekTo(target);   // v24 ⑤: 实时跟手已跳过就不再重复跳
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
            if (_host.IsPlaying) { _host.Pause(); _controls.Visibility = ViewStates.Visible; _playerTopBar.Visibility = ViewStates.Visible; ScheduleHide(); }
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
                // v20: 胶囊/竖条各自 0.7 秒自动收, 不再跟控制条绑 3.5 秒 (老板实锤「胶囊不自动消失」)
            });
            _uiHandler.PostDelayed(_hideRun, 3500);
        }

        /// <summary>v20 提示胶囊: 灵动岛式包孔 (TaoLive 同款)——文字按第一个空格拆两段分列孔两侧,
        /// 孔上无字; 0.7 秒无操作自动收。与竖条互斥不同屏。</summary>
        private void ShowHint(string text)
        {
            if (_hudBright is { Visibility: ViewStates.Visible }) { _hudBright.Visibility = ViewStates.Gone; }
            if (_hudVol is { Visibility: ViewStates.Visible }) { _hudVol.Visibility = ViewStates.Gone; }
            var sp = text.IndexOf(' ');
            if (sp > 0)
            {
                _gestureHintL!.Text = text[..sp];
                _gestureHintR!.Text = text[(sp + 1)..];
            }
            else
            {
                _gestureHintL!.Text = text;   // 无空格整段放孔左侧, 孔上无字
                _gestureHintR!.Text = "";
            }
            _gestureHint.Visibility = ViewStates.Visible;
            PositionHintPill();
            if (_hintHideRun != null) _uiHandler.RemoveCallbacks(_hintHideRun);
            _hintHideRun = new Java.Lang.Runnable(() => _gestureHint.Visibility = ViewStates.Gone);
            _uiHandler.PostDelayed(_hintHideRun, 700);
        }

        /// <summary>v20 亮度/音量竖条: 半透明轨道+亮白填充+单色图标, 填充高跟手; 0.7 秒无操作自动收。
        /// 与胶囊互斥——竖条亮相即收胶囊 (TaoLive 同款口径)。</summary>
        private void ShowHudBar(bool isBright, float fraction)
        {
            if (_gestureHint.Visibility == ViewStates.Visible) _gestureHint.Visibility = ViewStates.Gone;
            var panel = isBright ? _hudBright : _hudVol;
            var fill = isBright ? _hudBrightFill : _hudVolFill;
            if (panel is null || fill is null) return;
            float f = Math.Clamp(fraction, 0f, 1f);
            int trackH = TaoUi.Dp(this, 107);   // v22: 轨道取原尺寸 2/3 (160→107)
            int fillH = (int)(trackH * f);   // v24 ② (老板令「0 就是空」): 拉到底填充消失条空掉, 不再留可见头
            if (fill.LayoutParameters is FrameLayout.LayoutParams lp)
            {
                lp.Height = fillH;
                fill.RequestLayout();   // 原地改高必须触发重排才上屏 (TaoLive 实锤口径)
            }
            panel.Visibility = ViewStates.Visible;
            PositionHudBar(panel, isBright);
            var oldHide = isBright ? _hudBrightHide : _hudVolHide;
            if (oldHide != null) _uiHandler.RemoveCallbacks(oldHide);
            var newHide = new Java.Lang.Runnable(() => panel.Visibility = ViewStates.Gone);
            if (isBright) _hudBrightHide = newHide; else _hudVolHide = newHide;
            _uiHandler.PostDelayed(newHide, 700);
        }

        /// <summary>v20 构建竖条指示面板: 图标+半透明轨道+亮白填充 (播放页构建时各建一次)。</summary>
        private void BuildHudBar(bool isBright)
        {
            // v24 ①: 竖条跟主题——浅色留白上白轨道/白图标隐身, 换深轨道+深图标 (填充仍白, 深轨道上跳出)
            bool darkTheme = TaoTheme.Cur.Id == 2;
            var col = new LinearLayout(this) { Orientation = Orientation.Vertical };
            col.SetGravity(GravityFlags.Center);
            var icon = new IconView(this);
            icon.Bind(isBright ? IconKind.Sun : IconKind.Speaker, darkTheme ? Color.White : PlayerText());
            col.AddView(icon, new LinearLayout.LayoutParams(TaoUi.Dp(this, 16), TaoUi.Dp(this, 16)) { Gravity = GravityFlags.CenterHorizontal });   // v22: 取原尺寸 2/3 (24→16)

            var track = new FrameLayout(this);
            var trackBg = new GradientDrawable();
            trackBg.SetColor(darkTheme ? Color.Argb(80, 255, 255, 255) : Color.Argb(150, 30, 36, 40));   // v25 ②: 墨夜轨道更透, 纯白填充跳出
            trackBg.SetCornerRadius(TaoUi.Dp(this, 3));   // v22: 轨道收窄后圆角同步 (5→3)
            track.Background = trackBg;
            track.ClipToOutline = true;
            var fillBg = new GradientDrawable();
            fillBg.SetColor(Color.White);
            fillBg.SetCornerRadius(TaoUi.Dp(this, 3));   // v22: 同步
            var fill = new View(this) { Background = fillBg };
            track.AddView(fill, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, TaoUi.Dp(this, 3)) { Gravity = GravityFlags.Bottom });
            col.AddView(track, new LinearLayout.LayoutParams(TaoUi.Dp(this, 7), TaoUi.Dp(this, 107)));   // v22: 取原尺寸 2/3 (10×160→7×107)

            var panel = new FrameLayout(this) { Visibility = ViewStates.Gone };
            panel.AddView(col);
            _playerPanel.AddView(panel, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            if (isBright) { _hudBright = panel; _hudBrightFill = fill; _hudBrightIcon = icon; }
            else { _hudVol = panel; _hudVolFill = fill; _hudVolIcon = icon; }
        }

        /// <summary>v20 竖条落位: 竖屏贴左右缘 12dp、垂直居画面上半区黑区; 横屏垂直居中、左右两条同值镜像
        /// (v21 老板令「对称对称」): 距离取 max(8dp, 孔径+8dp) 避开左打孔。</summary>
        private void PositionHudBar(FrameLayout panel, bool left)
        {
            var lp = panel.LayoutParameters as FrameLayout.LayoutParams;
            if (lp is null) return;
            bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
            panel.Measure((int)MeasureSpecMode.Unspecified, (int)MeasureSpecMode.Unspecified);
            int barH = Math.Max(panel.MeasuredHeight, 1);
            if (landscape)
            {
                // v21: 横屏左右镜像同值——孔径读得到时避孔 (孔径+8dp), 读不到兜底 8dp; 两条完全对称
                int side = TaoUi.Dp(this, 8);
                var (_, _, holeD) = ReadHoleRect();
                if (holeD > 0) side = Math.Max(side, holeD + TaoUi.Dp(this, 8));
                lp.Gravity = GravityFlags.CenterVertical | (left ? GravityFlags.Left : GravityFlags.Right);
                lp.LeftMargin = side;
                lp.RightMargin = side;
                lp.TopMargin = 0;
            }
            else
            {
                // 竖屏: 落上半区黑区垂直居中; 画面上沿按片源比例推, 推不出兜底状态栏下 8dp
                lp.Gravity = GravityFlags.Top | (left ? GravityFlags.Left : GravityFlags.Right);
                lp.LeftMargin = left ? TaoUi.Dp(this, 12) : 0;
                lp.RightMargin = left ? 0 : TaoUi.Dp(this, 12);
                int videoTop = 0;
                var aspect = _host.VideoAspect;
                if (aspect > 0 && _playerPanel.Width > 0)
                {
                    int videoH = (int)(_playerPanel.Width / aspect);
                    videoTop = Math.Max(0, (_playerPanel.Height - videoH) / 2);
                }
                int safeTop = PortraitSafeTop();   // v25.4: 实报链替代静态高度 (静态不准机型 HUD 顶进状态栏)
                int margin = videoTop > barH ? (videoTop - barH) / 2 : safeTop + TaoUi.Dp(this, 8);
                lp.TopMargin = Math.Max(margin, safeTop + TaoUi.Dp(this, 8));
            }
            panel.LayoutParameters = lp;
        }

        /// <summary>v20 胶囊包孔落位 (TaoLive 同款口径): 胶囊中心对准孔心, 空档宽=孔径, 孔上无字;
        /// 文字差补平衡占位, 孔恒居胶囊正中; 无孔或几何读不到退回兜底位。
        /// 终宽按已知量解析计算, 不赌布局帧 (TaoLive vc127 口径)。
        /// v22 (老板令「横屏应该是竖胶囊」): 横屏孔在左缘竖排, 胶囊转竖排——上字+孔位空档+下字,
        /// 空档高=孔径横向贯通; 竖屏保持横排——左字+空档+右字。</summary>
        private void PositionHintPill()
        {
            var (cx, cy, d) = ReadHoleRect();
            var lp = _gestureHint.LayoutParameters as FrameLayout.LayoutParams;
            if (lp is null) return;
            bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
            _gestureHint.Orientation = landscape ? Orientation.Vertical : Orientation.Horizontal;
            _gestureHint.SetGravity(landscape ? GravityFlags.CenterHorizontal : GravityFlags.CenterVertical);
            _gestureHint.SetPadding(
                TaoUi.Dp(this, landscape ? 6 : 14),
                TaoUi.Dp(this, landscape ? 14 : 6),
                TaoUi.Dp(this, landscape ? 6 : 14),
                TaoUi.Dp(this, landscape ? 14 : 6));
            _gestureHint.Measure((int)MeasureSpecMode.Unspecified, (int)MeasureSpecMode.Unspecified);
            if (cy > 0 && d > 0)
            {
                int gap = Math.Max(d, TaoUi.Dp(this, 24));
                int diff;
                if (landscape)
                {
                    // 竖排: 空档高=孔径横向贯通, 上下文字高度差补平衡占位, 孔带恒居胶囊竖直正中
                    _gestureGap!.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, gap);
                    diff = _gestureHintL!.Height - _gestureHintR!.Height;
                    ((LinearLayout.LayoutParams)_gestureBalR!.LayoutParameters!).Width = 0;
                    ((LinearLayout.LayoutParams)_gestureBalR.LayoutParameters).Height = diff > 0 ? diff : 0;
                    ((LinearLayout.LayoutParams)_gestureBalL!.LayoutParameters!).Width = 0;
                    ((LinearLayout.LayoutParams)_gestureBalL.LayoutParameters).Height = diff < 0 ? -diff : 0;
                    _gestureHint.SetMinimumHeight(0);
                    _gestureHint.SetMinimumWidth(Math.Max(TaoUi.Dp(this, 44), d + TaoUi.Dp(this, 8)));
                    int ph = _gestureHint.PaddingTop + _gestureHint.PaddingBottom + Math.Max(_gestureHintL.Height, _gestureHintR.Height) * 2 + gap;
                    int pw = Math.Max(Math.Max(_gestureHint.Width, _gestureHint.MeasuredWidth), _gestureHint.MinimumWidth);
                    lp.Gravity = GravityFlags.Top | GravityFlags.Left;
                    lp.LeftMargin = Math.Max(0, cx - pw / 2);
                    lp.TopMargin = Math.Max(0, cy - ph / 2);
                }
                else
                {
                    // 横排 (原口径): 空档宽=孔径, 左右文字宽度差补平衡占位
                    _gestureGap!.LayoutParameters = new LinearLayout.LayoutParams(gap, 1);
                    diff = _gestureHintL!.Width - _gestureHintR!.Width;
                    ((LinearLayout.LayoutParams)_gestureBalR!.LayoutParameters!).Height = 0;
                    ((LinearLayout.LayoutParams)_gestureBalR.LayoutParameters).Width = diff > 0 ? diff : 0;
                    ((LinearLayout.LayoutParams)_gestureBalL!.LayoutParameters!).Height = 0;
                    ((LinearLayout.LayoutParams)_gestureBalL.LayoutParameters).Width = diff < 0 ? -diff : 0;
                    _gestureHint.SetMinimumWidth(0);
                    _gestureHint.SetMinimumHeight(Math.Max(TaoUi.Dp(this, 44), d + TaoUi.Dp(this, 8)));
                    int pw = _gestureHint.PaddingLeft + _gestureHint.PaddingRight + Math.Max(_gestureHintL.Width, _gestureHintR.Width) * 2 + gap;
                    int ph = Math.Max(Math.Max(_gestureHint.Height, _gestureHint.MeasuredHeight), _gestureHint.MinimumHeight);
                    lp.Gravity = GravityFlags.Top | GravityFlags.Left;
                    lp.LeftMargin = Math.Max(0, cx - pw / 2);
                    // v25.1 (老板真机反馈「竖屏胶囊对孔没有对准, 应该整体往上」): 原 8dp 钳制把胶囊压低——
                    // 挖孔机型孔心很贴顶, cy-ph/2 常为负被钳到 8dp, 孔跑到空档上方。改 0 起钳, 胶囊如实包孔。
                    lp.TopMargin = Math.Max(0, cy - ph / 2);
                }
                _gestureBalL.RequestLayout();
                _gestureBalR.RequestLayout();
            }
            else
            {
                // 无孔或几何读不到: 竖屏顶部居中 / 横屏左缘垂直居中, 空档收窄, 平衡占位归零
                _gestureGap!.LayoutParameters = landscape
                    ? new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, TaoUi.Dp(this, 8))
                    : new LinearLayout.LayoutParams(TaoUi.Dp(this, 8), 1);
                ((LinearLayout.LayoutParams)_gestureBalL!.LayoutParameters!).Width = 0;
                ((LinearLayout.LayoutParams)_gestureBalL.LayoutParameters).Height = 0;
                ((LinearLayout.LayoutParams)_gestureBalR!.LayoutParameters!).Width = 0;
                ((LinearLayout.LayoutParams)_gestureBalR.LayoutParameters).Height = 0;
                if (landscape)
                {
                    lp.Gravity = GravityFlags.Left | GravityFlags.CenterVertical;
                    lp.LeftMargin = TaoUi.Dp(this, 8);
                    lp.TopMargin = 0;
                }
                else
                {
                    lp.Gravity = GravityFlags.Top | GravityFlags.CenterHorizontal;
                    lp.LeftMargin = 0;
                    lp.TopMargin = PortraitSafeTop() + TaoUi.Dp(this, 2);   // v25.4: 实报链替代静态高度
                }
            }
            _gestureHint.LayoutParameters = lp;
        }

        /// <summary>v20 孔区几何 (TaoLive 同款口径): 系统报孔位矩形用真值; 不报的机型按方向推——
        /// 竖屏按状态栏高度推孔径 (挖孔机状态栏高度≈孔径), 孔心=孔带底缘−半径;
        /// 横屏孔落左缘垂直居中, 直径≈左缘孔带宽。</summary>
        private (int Cx, int Cy, int Diameter) ReadHoleRect()
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(28)) return (0, 0, 0);
            try
            {
                var cutout = Window!.DecorView!.RootWindowInsets?.DisplayCutout;
                var rect = cutout?.BoundingRects?.FirstOrDefault();
                if (rect is { } r && r.Width() > 0)
                    return (r.CenterX(), r.CenterY(), r.Width());
                if (cutout is { } c)
                {
                    bool landscape = Resources!.Configuration!.Orientation == Android.Content.Res.Orientation.Landscape;
                    if (landscape)
                    {
                        if (c.SafeInsetLeft > 0)
                            return (c.SafeInsetLeft / 2, Resources.DisplayMetrics!.HeightPixels / 2, c.SafeInsetLeft);
                    }
                    else if (c.SafeInsetTop > 0)
                    {
                        int holeD = TaoUi.StatusBarHeight(this);
                        if (holeD <= 0) holeD = TaoUi.Dp(this, 28);
                        holeD = Math.Min(holeD, c.SafeInsetTop);
                        return (Resources.DisplayMetrics!.WidthPixels / 2, Math.Max(c.SafeInsetTop - holeD / 2, TaoUi.Dp(this, 14)), holeD);
                    }
                }
            }
            catch { }
            return (0, 0, 0);
        }

        /// <summary>v21 顶栏留白统一落点 (老板实锤「横屏顶栏遮系统状态」): 状态栏 inset>0 → top=inset+8dp,
        /// inset=0 (横屏真沉浸) → top=8dp; bottom=8dp 上下对称; 左右 12dp 不变。
        /// inset 值来自系统回调 (TopBarInsetsListener) 或 DecorView 现读, 不再赌沉浸式归零。</summary>
        internal void UpdateTopBarInsets()
        {
            int insetTop = _topBarInsetTop;
            if (insetTop < 0) insetTop = ReadSystemBarTopInset();   // 尚未收到回调时现读一次
            ApplyTopBarPadding(Math.Max(insetTop, 0));
        }

        private void ApplyTopBarPadding(int insetTop)
        {
            if (_playerTopBar is null) return;
            int top = insetTop > 0 ? insetTop + TaoUi.Dp(this, 8) : TaoUi.Dp(this, 8);
            _playerTopBar.SetPadding(TaoUi.Dp(this, 12), top, TaoUi.Dp(this, 12), TaoUi.Dp(this, 8));
        }

        /// <summary>v25.4 竖屏顶避让统一实报链 (老板铁律「同类入口全量排查」): 回调账 (_topBarInsetTop)
        /// → 现读 (ReadSystemBarTopInset) → 静态兜底, 与 UpdateTopBarInsets 同源。
        /// HUD 竖条最低边距与手势胶囊竖屏顶距两处共用; 横屏不适用——沉浸时 inset=0 须保持
        /// v20 上下取等口径, 不得退静态 (静态高度会把横屏内容压向下方)。</summary>
        private int PortraitSafeTop()
        {
            int inset = _topBarInsetTop >= 0 ? _topBarInsetTop : ReadSystemBarTopInset();
            return inset > 0 ? inset : TaoUi.StatusBarHeight(this);
        }

        private int ReadSystemBarTopInset()
        {
            try
            {
                var ri = Window!.DecorView!.RootWindowInsets;
                if (ri is null) return 0;
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                    return ri.GetInsets(WindowInsets.Type.SystemBars())?.Top ?? 0;
                return ri.SystemWindowInsetTop;
            }
            catch { return 0; }
        }

        /// <summary>v21 顶栏 inset 监听: 系统派发 inset 变化 (转屏/沉浸切换) 时动态重落顶栏 padding。
        /// 存字段防 GC, 匿名监听器被回收后 inset 变化不再回调。</summary>
        internal void OnTopBarInset(int insetTop)
        {
            _topBarInsetTop = insetTop;
            ApplyTopBarPadding(Math.Max(insetTop, 0));
        }

        internal sealed class TopBarInsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
        {
            private readonly MainActivity _a;
            public TopBarInsetsListener(MainActivity a) { _a = a; }
            public WindowInsets OnApplyWindowInsets(View? v, WindowInsets? insets)
            {
                int top = 0;
                if (insets != null)
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(30))
                        top = insets.GetInsets(WindowInsets.Type.SystemBars())?.Top ?? 0;
                    else top = insets.SystemWindowInsetTop;
                }
                _a.OnTopBarInset(top);
                return insets!;
            }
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

        /// <summary>倍速: 贴倍速钮上方的小下拉卡片 (v19: 原全屏大卡片被误当全屏切换)</summary>
        internal void ShowSpeedDialog()
        {
            float[] rates = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f, 3.0f };
            var labels = new string[rates.Length];
            for (int i = 0; i < rates.Length; i++)
                labels[i] = (Math.Abs(rates[i] - _currentRate) < 0.01f ? "●  " : "○  ")
                    + (rates[i] == 1.0f ? "1.0x (正常)" : rates[i] + "x");
            TaoPopup.ShowMenu(this, _speedBtn!, labels.Select((t, i) => (t, (Action)(() =>
            {
                _currentRate = rates[i];
                _host.SetRate(_currentRate);
                SaveRate();
                _speedBtn!.Text = SpeedLabel();   // v3.13 倍速钮同步显示实际倍率
                TaoUi.Toast(this, $"倍速: {_currentRate}x (已记住)");
            }))).ToArray(), belowLeft: false, title: "倍速");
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
                $"画质引擎: {(AppSettings.Current.AuraEnabled ? "开" : "关")}",
                $"画面比例: {new[] { "跟随片源", "16:9", "4:3" }[_aspectIdx]}",
                "字幕轨道",
                "音轨",
                "画中画",
            };
            TaoPopup.ShowMenu(this, _playerMoreBtn!, items.Select(t => (t, (Action)(() =>
            {
                if (t.StartsWith("循环播放")) { _host.LoopEnabled = !_host.LoopEnabled; TaoUi.Toast(this, _host.LoopEnabled ? "循环播放: 开" : "循环播放: 关"); }
                else if (t.StartsWith("自动旋转")) { AppSettings.Current.AutoRotate = !AppSettings.Current.AutoRotate; SaveSettingsSafe(); ApplyRotationMode(); TaoUi.Toast(this, AppSettings.Current.AutoRotate ? "自动旋转: 开 (陀螺仪接管, 全屏钮收起)" : "自动旋转: 关 (竖屏持稳, 全屏钮手动切)"); }
                else if (t.StartsWith("画质引擎")) { AppSettings.Current.AuraEnabled = !AppSettings.Current.AuraEnabled; SaveSettingsSafe(); AuraWiring.SyncEnabled(); TaoUi.Toast(this, AppSettings.Current.AuraEnabled ? "画质引擎: 开 (下一次起播生效)" : "画质引擎: 关 (下一次起播生效)"); }
                else if (t.StartsWith("画面比例")) ShowAspectDialog();
                else if (t == "字幕轨道") ShowTrackDialog(true);
                else if (t == "音轨") ShowTrackDialog(false);
                else EnterPipMode();
            }))).ToArray(), belowLeft: true, title: "更多");   // v3.13 投屏/倍速升级为专用按钮, 不再占菜单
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
