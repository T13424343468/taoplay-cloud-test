using System;
using System.Collections.Generic;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Views;
using Android.Widget;
using Android.Database;
using TaoPlay.Phone.Bll;
using TaoPlay.Phone.Model;
using TaoPlay.Phone.Dal;
using TaoPlay.Platform;
using TaoPlay.Pipeline;
using OperationCanceledException = System.OperationCanceledException;

using Uri = Android.Net.Uri;

namespace TaoPlay.Phone
{
    /// <summary>
    /// TaoPlay 手机版 v3.0 重做版 — 核心 (partial, 主页见 MainActivity.Home, 播放页见 MainActivity.Player)。
    /// 设计约定 (Tao 系最新标准):
    /// · 启动即钉基调: 先按设置应用三象主题 (0水墨/1天青/2墨夜), 再建界面;
    /// · 颜色只出自 TaoPalette 事实源, 界面层零写死色值;
    /// · 耗时操作 (扫描/删除/设置落盘) 全部后台线程, 主线程只碰内存与界面;
    /// · 按钮纯图标加大、整格命中; 文案说人话: 报错给可执行指引、状态如实。
    /// </summary>
    [Activity(Label = "TaoPlay", MainLauncher = true, Exported = true,
        LaunchMode = LaunchMode.SingleTask,
        ScreenOrientation = ScreenOrientation.Portrait,
        Theme = "@android:style/Theme.Material.NoActionBar",
        SupportsPictureInPicture = true,
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.KeyboardHidden)]
    // v3.13.1: 开放「接收外部播放」入口——TaoZip 等文件管理器点视频可直接定向到道播放起播
    [IntentFilter(new[] { Intent.ActionView }, Categories = new[] { Intent.CategoryDefault }, DataSchemes = new[] { "content" }, DataMimeType = "video/*")]
    public partial class MainActivity : Activity
    {
        // ---- 媒体库与播放内核 ----
        internal readonly List<VideoItem> _videos = new();
        internal readonly List<VideoItem> _filtered = new();
        internal readonly VideoHost _host = new();
        internal bool _inPlayer;
        internal CancellationTokenSource? _scanCts;
        internal readonly Dictionary<string, Uri> _mediaUris = new(StringComparer.OrdinalIgnoreCase);

        // ---- 面板与关键控件 (主页/播放页各自的 partial 里赋值) ----
        internal FrameLayout _root = null!;
        internal LinearLayout _homePanel = null!;
        internal FrameLayout _playerPanel = null!;
        internal TextView _status = null!, _title = null!, _timeCur = null!, _timeDur = null!, _homeHint = null!;   // v3.13 时间拆当前/总时长两处
        internal TextView _playerStatus = null!;
        internal LinearLayout _gestureHint = null!;   // v20: 灵动岛式提示胶囊 (左字+孔位空档+右字, 包住摄像头孔)
        internal TextView? _gestureHintL, _gestureHintR;   // v20: 胶囊左右两段文字 (孔上无字)
        internal View? _gestureGap, _gestureBalL, _gestureBalR;   // v20: 孔位空档与左右平衡占位
        internal Java.Lang.Runnable? _hintHideRun;    // v20: 胶囊 0.7 秒无操作自动收
        internal FrameLayout? _hudBright, _hudVol;    // v20: 亮度/音量竖条指示 (TaoLive 同款, 左亮右音)
        internal View? _hudBrightFill, _hudVolFill;   // v20: 竖条填充 (高度=比例)
        internal IconView? _hudBrightIcon, _hudVolIcon;
        internal Java.Lang.Runnable? _hudBrightHide, _hudVolHide;   // v20: 竖条 0.7 秒无操作自动收
        internal ListView _list = null!;
        internal LinearLayout _controls = null!, _batchBar = null!;
        internal SeekBar _seek = null!;
        internal VideoAdapter _adapter = null!;
        internal FrameLayout? _unlockBtn;
        internal View? _fullscreenBtn;   // v3.3: 全屏也是玻璃圆钮 (FrameLayout), 图标切换走 SetGlassIcon
        internal IconView? _themeBtn, _settingsBtn;   // v3.10 右上只留主题/设置两钮: 其余功能收进设置钮的菜单卡片
        internal TextView? _selCount, _selAllBtn;   // 批量操作栏: 已选计数 / 全选钮文案
        internal View? _playerMoreBtn;            // 播放页更多圆钮: 顶部控制行右缘, 功能卡片在其下方唤起
        internal View? _backBtn, _castBtn, _lockBtn;   // v3.13 播放页: 返回/投屏(右上)/锁定(左侧居中)
        internal TextView? _speedBtn;   // v3.13 倍速(右下, 文字钮需显示倍率)
        internal bool _hostInit;   // v3.13 播放内核只初始化一次 (主题原位重绘不重复)
        internal LinearLayout _playerTopBar = null!;   // v3.4 顶部控制行 (取代原顶部标题条)
        internal FrameLayout? _pauseBtn;          // 播放页播放/暂停圆钮
        internal FrameLayout? _centerPlayBtn;     // v3.22.4 画面正中播放浮钮 (暂停态亮, 播放态隐)
        internal Java.Lang.Runnable? _hideUnlockRun;  // v3.22.4 锁定态解锁键 2.5 秒自动消失
        internal long _lockBackArmedMs;           // v3.22.4 锁定态返回键二次确认时间戳
        internal TextView? _aiStatusFps, _aiStatusRes;   // v3.20.5 底栏中间状态小字: 第一行帧率/第二行分辨率
        internal TopBarInsetsListener? _topBarInsetsListener;   // v21: 顶栏 inset 监听器存字段防 GC
        internal int _topBarInsetTop = -1;   // v21: 最近一次系统状态栏 inset top (-1=尚未收到回调)
        internal int _homeInsetTop = -1;     // v25.3: 列表页 (主页/抽屉) 最近一次状态栏 inset top (-1=尚未收到回调)
        // v25.2: v25.1 状态栏系统条带 (_sysBarStrip/SysBarInsetsListener) 按老板令「状态栏全透明不是主题色」整条拆除

        // ---- v3.18.6 拖动进度条预览 ----
        internal LinearLayout? _seekPreview;                 // 拖动中浮层 (预览图+时间)
        internal ImageView? _seekPrevImg;                    // 预览帧
        internal TextView? _seekPrevTime;                    // 拖到的时间
        internal global::Android.Media.MediaMetadataRetriever? _seekRetr;   // 预览取帧器 (换片重建)
        internal string? _seekRetrPath;                      // 取帧器当前绑定路径
        internal readonly object _seekRetrLock = new();
        internal readonly Dictionary<int, Bitmap?> _seekFrames = new();   // 秒级帧缓存 (值可空=负缓存)
        internal long _seekLastFetchMs;                      // 抽帧节流
        internal bool _seekPreviewWired;                     // CurrentPathChanged 只挂一次

        // ---- 界面状态 ----
        internal bool _galleryMode = true;
        internal string _filterKw = "";
        internal readonly Dictionary<string, Bitmap> _thumbs = new();
        private readonly object _thumbLock = new();   // 缩略图缓存族 (_thumbs/_thumbFailed/_thumbOrder/_thumbWarmed) 的统一闸门: UI 线程与解码线程并发读写, Dictionary 不加锁会损坏

        // ---- 多选与删除 ----
        internal bool _selectMode;
        internal readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>已发给系统删除确认的路径清单 (requestCode 42 的结果回来时按它收尾)</summary>
        internal List<string>? _pendingDeletePaths;

        // ---- 播放页状态 ----
        internal bool _locked, _fullscreen, _seekDragging, _boosting;
        internal float _currentRate = 1f, _boostRate = 1f;
        internal long _lastPosMs;
        internal int _aspectIdx;   // 0跟随片源 1=16:9 2=4:3
        internal float _gLastX, _gLastY;
        internal int _gMode;       // 0未定 1水平快进 2左侧亮度 3右侧音量
        internal long _gSeekMs;
        internal float _gBrightStart;   // v20: 亮度手势起点 (绝对映射不跳变)
        internal int _gVolStart, _gVolLast;   // v20: 音量手势起点档与上次落档
        internal bool _gEdgeFired;      // v23 四边区: 本次手势边缘动作已触发 (右缘左滑退全屏/呼抽屉, 一次一发)
        internal long _gLiveSeekLastMs = -100000;   // v24 ⑤: 实时跟手上次跳转时刻 (250ms 节流)
        internal long _gLiveSeekTarget = long.MinValue;   // v24 ⑤: 实时跟手已跳到的目标位置 (松手去重)
        internal const float GInsetRatio = 0.20f;   // v23 四边区 (TaoLive vc183 同款): 四边各留 20% 等比——
                                                    // 快进快退只在中央 60%×60% 起手; 左右 20% 环带=左亮右音;
                                                    // 右缘左滑=横屏退全屏; 左缘右滑=抽屉开关 (v24 ④); 上下边缘留白防误触

        /// <summary>v23 (老板令「退出播放/切后台/退出都把亮度交还系统」): 手势调的是窗口级亮度覆盖,
        /// 不交还的话整个应用窗口一直锁在调过的值。恢复 -1=系统默认; 音量本就是系统级无需处理。</summary>
        internal void RestoreSystemBrightness()
        {
            try
            {
                var attr = Window?.Attributes;
                if (attr == null || Window == null) return;
                if (attr.ScreenBrightness >= 0)
                {
                    attr.ScreenBrightness = -1f;
                    Window.Attributes = attr;
                }
            }
            catch (Exception ex) { AppLog.W($"[safe] 亮度交还系统失败: {ex.Message}"); }
        }

        // ---- 基础设施 ----
        internal readonly Handler _uiHandler = new(Looper.MainLooper!);
        internal Java.Lang.Runnable? _hideRun, _homeHintRun;
        internal bool _needRescanOnResume;
        private static readonly SemaphoreSlim _scanGate = new(1, 1);

        // ---- 媒体库联动扫描 ----
        // 根因 (云测 run 47313680120 实证): 启动扫描是一次性的, 媒体库索引常晚于应用启动,
        // 首扫落空后列表永远空着, 冷重启才扫到。补两条自动补扫路: 内容观察者 + 落空重试。
        private const int MediaChangeDebounceMs = 1500;   // 媒体库连续变更只扫最后一次
        private const int EmptyScanRetryDelayMs = 5000;   // 首扫落空后的补扫间隔
        private const int EmptyScanRetryMax = 3;          // 落空补扫上限, 给慢索引机型留时间
        private MediaStoreWatcher? _mediaWatcher;
        private Java.Lang.Runnable? _mediaRescanRun;      // 防抖/补扫共用的重扫动作, 可 RemoveCallbacks
        private int _emptyScanRetries;
        private static readonly object _settingsIoLock = new();

        // ================= 生命周期 =================

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            global::Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (s, e) => SaveCrash(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => SaveCrash(e.ExceptionObject as Exception);
            try { OnCreateInner(savedInstanceState); }
            catch (Exception ex) { SaveCrash(ex); throw; }
        }

        // v25.2: ConfigChanges 含 Orientation, 转屏不重建 Activity——这里即时落横屏沉浸 (播放页横屏一律藏状态栏)
        public override void OnConfigurationChanged(global::Android.Content.Res.Configuration newConfig)
        {
            base.OnConfigurationChanged(newConfig);
            ApplyPlayerImmersive();
        }

        private void OnCreateInner(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            // v25.2 (老板令「状态栏用全透明而不是主题色」): 状态栏底色是系统默认色块 (全树零处着色),
            // 这里显式钉成全透明——状态栏区域不再有任何色块, 内容直接铺到状态栏底下。
#pragma warning disable CA1422 // API 35+ 标弃但仍生效, 全树唯一状态栏着色点, 透明即无色块
            Window!.SetStatusBarColor(Android.Graphics.Color.Transparent);
#pragma warning restore CA1422

            // 设置目录: 应用私有目录 (无需任何权限)
            AppSettings.BaseDir = GetExternalFilesDir(null)!.AbsolutePath;
            AppSettings.Current = SettingsFile.Load(AppSettings.BaseDir);
            _galleryMode = AppSettings.Current.GalleryMode;   // v3.18.2: 排列模式重启保持

            // v3.18.5: 平台层日志出口在此接上
            PlatformLog.Sink = AppLog.W;
            PipelineLog.Sink = AppLog.W;

            // TaoAura 画质引擎装配 (2026-12-06 引擎接入令): 日志/屏幕账/开关/挂点工厂一次接好, 默认关=直出
            AuraWiring.Attach(this);

            // 启动即钉基调: 界面构建之前先落主题, 深色系统的机器也不许开局错底
            // v25.1 (老板令「主题跟随系统」): 跟随系统开=系统深浅色定主题 (浅→水墨/深→墨夜), 关=沿用上次选的象
            if (AppSettings.Current.ThemeFollowSystem)
                TaoTheme.Apply(TaoTheme.FollowSystemId(IsSystemDark()));
            else
                TaoTheme.ApplyFromSettings();

            EnsureDefaultFolders();
            TaoUi.EnsureScale(this);   // v20 第9项: 界面构建前装载屏幕短边等比基准
            BuildHome();
            BuildPlayer();
            BuildOverlayPanels();
            SetContentView(_root);

            // 媒体库变化自动补扫: 索引完成/媒体增删都会触发; 防抖后按权限与页面状态决定扫不扫
            _mediaRescanRun = new Java.Lang.Runnable(() =>
            {
                if (MediaPermissionGranted && !_inPlayer) StartScan();
            });
            _mediaWatcher = new MediaStoreWatcher(this);
            ContentResolver!.RegisterContentObserver(MediaStore.Video.Media.ExternalContentUri!, true, _mediaWatcher);

            RequestStorageAccess();
            StartScan();

            _host.StatusChanged += s => RunOnUiThread(() =>
            {
                _playerStatus.Text = s;
                _playerStatus.Visibility = string.IsNullOrEmpty(s) ? ViewStates.Gone : ViewStates.Visible;
            });
            _host.TimeUpdated += (t, len) => RunOnUiThread(() =>
            {
                _lastPosMs = t;
                if (!_seekDragging && _seek.Max > 0)
                {
                    _seek.Progress = (int)(t * 1000 / Math.Max(len, 1));
                    _timeCur.Text = FormatMs(t);   // v3.13 时间分列进度条两端
                    _timeDur.Text = FormatMs(len);
                }
                // 记住总时长, 供列表画观看进度条 (时长变化或首次得知时落盘)
                var cp = _host.CurrentPath;
                if (len > 0 && cp != null && (!AppSettings.Current.Durations.TryGetValue(cp, out var old) || Math.Abs(old - len) > 1000))
                {
                    AppSettings.Current.Durations[cp] = len;
                    SaveSettingsSafe();   // 播放中频繁触发, 绝不为主线程写盘
                }
            });
            _host.PlaybackEnded += () => RunOnUiThread(() =>
            {
                _host.PlayNext();
            });
            // 换集/切视频时同步刷新标题 (含自动连播和循环重播)
            _host.CurrentPathChanged += p => RunOnUiThread(() =>
            {
                var name = p == null ? "" : System.IO.Path.GetFileName(p);
                _title.Text = name;
            });

            // v3.13.1: 冷启动也可能带 ACTION_VIEW 进来 (进程没活时点 TaoZip 视频走 OnCreate)
            HandleExternalPlay(Intent);
        }

        // ================= 外部播放 (v3.13.1) =================

        /// <summary>应用活着时再次被 ACTION_VIEW 唤起 (SingleTask): 直接接新片起播。</summary>
        protected override void OnNewIntent(Intent? intent)
        {
            base.OnNewIntent(intent);
            HandleExternalPlay(intent);
        }

        /// <summary>接收外部播放请求: TaoZip 等文件管理器用 content:// 定向点视频, 亮出播放页后拷贝起播。</summary>
        private void HandleExternalPlay(Intent? intent)
        {
            if (intent == null || intent.Action != Intent.ActionView) return;
            var uri = intent.Data;
            if (uri == null) return;
            try
            {
                ShowPlayer(true);                       // 先亮播放页, 画面出口挂稳再起播 (v3.11 同款次序)
                _host.PlayContentUri(uri);
                var name = QueryDisplayName(uri);
                if (name != null) _title.Text = name;   // 标题显示原文件名, 不给用户看缓存临时名
            }
            catch (Exception ex)
            {
                TaoUi.Toast(this, "接收播放请求没成功: " + ex.Message, long_: true);
            }
        }

        /// <summary>向内容提供器要原文件名 (TaoZip FileProvider 会带 DISPLAY_NAME), 要不到就返回空。</summary>
        private string? QueryDisplayName(global::Android.Net.Uri uri)
        {
            try
            {
                using var c = ContentResolver!.Query(uri, new[] { "display_name" }, null, null, null);
                if (c != null && c.MoveToFirst())
                {
                    var idx = c.GetColumnIndex("display_name");
                    if (idx >= 0) return c.GetString(idx);
                }
            }
            catch (Exception ex) { AppLog.W($"[safe] 显示名查询失败: {ex.Message}"); }
            return null;
        }

        // ================= 主题原位重绘 (v3.13) =================

        /// <summary>主题切换只重画样式: 界面视图树原位重建, _videos/_filtered/扫描进度原样保留,
        /// 不再 Recreate 触发整页重建与媒体库重扫。新视图构建时从 TaoTheme 取新色值, 零残留。</summary>
        private void ReapplyTheme()
        {
            var kw = _filterKw;
            var statusText = _status.Text;
            var hintVisible = _homeHint.Visibility == ViewStates.Visible;
            if (_selectMode) ExitSelectMode();   // 多选状态不跨重绘保留, 先干净退出
            _inPlayer = false;                   // 换主题入口只在主页, 播放页状态一并复位
            BuildHome();
            BuildPlayer();
            BuildOverlayPanels();
            SetContentView(_root);
            _searchInput.Text = kw;              // 触发 TextChanged 走一遍重过滤 (数据不动, 只重绑定)
            RebuildFiltered();                   // 空关键词时 TextChanged 不触发, 这里兜底刷新绑定
            _status.Text = statusText;
            if (hintVisible) _homeHint.Visibility = ViewStates.Visible;
        }

        protected override void OnResume()
        {
            base.OnResume();
            // 纹理载体退后台不回收画面层: 回前台只重挂出口, 不重建内核
            if (_inPlayer && _host.CurrentPath != null)
            {
                ApplyRotationMode();   // 方向按当前设置原样重设, 防后台转向残留
                _carrier.Post(() => _host.ReattachVideoView());
            }
            // 回前台一律按播放内核真实状态重刷按钮, 杜绝「停着却亮暂停键」的脱节
            if (_inPlayer) RunOnUiThread(() => { try { UpdatePlaybackUi(); } catch (Exception ex) { AppLog.W($"回前台刷按钮失败: {ex.GetType().Name} {ex.Message}"); } });
            // 从系统权限页回来时, 若刚授权则自动重扫。
            // 修复: 首启 OnCreate 设标记后, 授权页弹出前 OnResume 先到, 旧逻辑把标记当场消费掉,
            // 用户授完权回来标记已空 → 不再自动扫, 只能手动点重扫。改为: 授权未成不消费标记, 留给下一次回前台。
            if (_needRescanOnResume)
            {
                if (MediaPermissionGranted)
                {
                    _needRescanOnResume = false;
                    StartScan();
                }
            }
            else if (!MediaPermissionGranted && _videos.Count == 0)
            {
                RequestStorageAccess();
            }
        }

        /// <summary>切到后台: 存进度; 退出应用则停播, 只是暂时离开则自动暂停 (回来手动继续)</summary>
        protected override void OnPause()
        {
            base.OnPause();
            RestoreSystemBrightness();   // v23 (老板令): 切后台把亮度交还系统, 回来自动按 0.5 起手重调
            try
            {
                if (!_inPlayer || _host.CurrentPath == null) return;
                if (IsFinishing)
                {
                    _host.Stop();
                }
                else if (_host.IsPlaying)
                {
                    _host.SaveProgress();
                    _host.Pause();
                    RunOnUiThread(() =>
                    {
                        try { UpdatePlaybackUi(); } catch (Exception ex) { AppLog.W($"[safe] 暂停后界面同步失败: {ex.Message}"); }   // v3.22.4: 切后台自动暂停后按钮立即同步 (停着亮播放键+中间出播放钮)
                        TaoUi.Toast(this, "已暂停并记住进度");
                    });
                }
                else
                {
                    _host.SaveProgress();
                }
            }
            catch (Exception ex) { AppLog.W($"切后台收尾失败: {ex.GetType().Name} {ex.Message}"); }
        }

        public override void OnBackPressed()
        {
            if (_drawerShown) { HideDrawerList(); return; }   // v23: 抽屉开着先收抽屉
            if (TaoPopup.DismissAll()) return;   // 卡片弹层 (菜单/对话框): 返回键先收它
            if (_selectMode) { ExitSelectMode(); return; }
            if (_inPlayer)
            {
                if (_locked)
                {
                    // v3.22.4: 锁定态按返回第一次只提示, 2 秒内第二次才退出 (防手滑关掉播放器)
                    if (Java.Lang.JavaSystem.CurrentTimeMillis() - _lockBackArmedMs < 2000) { _lockBackArmedMs = 0; }
                    else { _lockBackArmedMs = Java.Lang.JavaSystem.CurrentTimeMillis(); TaoUi.Toast(this, "再按一次返回键退出"); return; }
                }
                _host.Stop();
                ShowPlayer(false);
                return;
            }
#pragma warning disable CA1422 // OnBackPressed 在 API 33+ 标弃, 但未接预测式返回前仍是唯一出口
            base.OnBackPressed();
#pragma warning restore CA1422
        }

        /// <summary>系统删除确认 (requestCode 42) 的结果: 用户点头才把文件从列表摘掉, 取消则不动 (N1)。</summary>
        protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            if (requestCode != 42) return;
            var paths = _pendingDeletePaths;
            _pendingDeletePaths = null;
            if (resultCode == Result.Ok && paths != null) RemoveFromLists(paths);
        }

        public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
        {
            if (grantResults.Length > 0 && grantResults[0] == Permission.Granted)
            {
                _needRescanOnResume = false;
                StartScan();
                return;
            }
            RunOnUiThread(() =>
            {
                _status.Text = "没有权限就读不了视频, 点这里重新授权";
                TaoPopup.ShowMessage(this, "需要媒体权限",
                    "扫描手机里的视频需要「照片和视频」权限。点下面的按钮去设置里允许, 回来就会自动开始扫描。",
                    new (string, Action?, bool)[]
                    {
                        ("暂不", null, false),
                        ("去应用设置", () =>
                        {
                            try
                            {
                                StartActivity(new Intent(global::Android.Provider.Settings.ActionApplicationDetailsSettings,
                                    Uri.Parse("package:" + PackageName)));
                            }
                            catch { TaoUi.Toast(this, "没能打开设置, 请手动到系统设置里给 TaoPlay 授权"); }
                        }, false),
                    });
            });
        }

        protected override void OnDestroy()
        {
            RestoreSystemBrightness();   // v23 (老板令): 退出应用把亮度交还系统
            _scanCts?.Cancel();
            if (_mediaWatcher != null)
            {
                try { ContentResolver?.UnregisterContentObserver(_mediaWatcher); }
                catch (Exception ex) { AppLog.W($"[safe] 注销媒体库观察者失败: {ex.Message}"); }
                _mediaWatcher = null;
            }
            if (_mediaRescanRun != null) _uiHandler.RemoveCallbacks(_mediaRescanRun);
            ReleaseSeekPreviewResources();
            try { _lanServer?.Dispose(); } catch (Exception ex) { AppLog.W($"[safe] 投屏服务释放失败: {ex.Message}"); }
            _lanServer = null;
            _host.Dispose();
            base.OnDestroy();
        }

        // ================= 设置与权限 =================

        private void EnsureDefaultFolders()
        {
            var s = AppSettings.Current;
            if (s.ScanFolders.Count == 0 || s.ScanFolders.TrueForAll(f => !Directory.Exists(f)))
            {
                s.ScanFolders.Clear();
                foreach (var t in new[] {
                    global::Android.OS.Environment.DirectoryMovies,
                    global::Android.OS.Environment.DirectoryDownloads,
                    global::Android.OS.Environment.DirectoryDcim })
                {
                    var d = global::Android.OS.Environment.GetExternalStoragePublicDirectory(t);
                    if (d != null) s.ScanFolders.Add(d.AbsolutePath);
                }
            }
            SaveSettingsSafe();
        }

        private void RequestStorageAccess()
        {
            // 授权口径对齐旧版 v3.22.4: Android 11+ 直达本应用「所有文件访问」开关页,
            // 直达失败退总列表页, 再失败提示手动开; 旧系统 (API<30) 走 READ_EXTERNAL_STORAGE 弹窗
            _needRescanOnResume = true;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                if (global::Android.OS.Environment.IsExternalStorageManager)
                {
                    StartScan();
                    return;
                }
                try
                {
                    StartActivity(new Intent(Settings.ActionManageAppAllFilesAccessPermission,
                        Uri.Parse("package:" + PackageName)));
                    return;
                }
                catch (Exception ex) { AppLog.W($"直达所有文件访问页失败: {ex.GetType().Name} {ex.Message}"); }
                try
                {
                    StartActivity(new Intent(Settings.ActionManageAllFilesAccessPermission));
                    return;
                }
                catch (Exception ex) { AppLog.W($"拉起所有文件访问总页失败: {ex.GetType().Name} {ex.Message}"); }
                Toast.MakeText(this, "请在系统设置中授予本应用「所有文件访问」权限后重试", ToastLength.Long)?.Show();
            }
            else
            {
                RequestPermissions(new[] { global::Android.Manifest.Permission.ReadExternalStorage }, 1);
            }
        }

        internal bool MediaPermissionGranted =>
            OperatingSystem.IsAndroidVersionAtLeast(30)
                ? global::Android.OS.Environment.IsExternalStorageManager
                : CheckSelfPermission(global::Android.Manifest.Permission.ReadExternalStorage) == Permission.Granted;

        /// <summary>设置落盘统一走后台线程: 主线程写文件会造成卡顿甚至 ANR。
        /// 序列化在入队前完成 (快照), 磁盘写入与可能的并发写串行化, 后写覆盖先写。</summary>
        internal void SaveSettingsSafe()
        {
            var snapshot = AppSettings.Current;
            System.Threading.Tasks.Task.Run(() =>
            {
                lock (_settingsIoLock)
                {
                    try { SettingsFile.Save(snapshot); } catch (Exception ex) { AppLog.W($"[safe] 设置落盘失败: {ex.Message}"); }
                }
            });
        }

        // ================= 扫描 =================

        /// <summary>媒体库内容观察者: 系统索引完成/媒体增删时回调, 治「首启扫描时媒体库还没索引好」。</summary>
        private sealed class MediaStoreWatcher : ContentObserver
        {
            private readonly MainActivity _owner;
            public MediaStoreWatcher(MainActivity owner) : base(owner._uiHandler) { _owner = owner; }
            public override void OnChange(bool selfChange) => _owner.OnMediaStoreChanged();
        }

        /// <summary>媒体库变化入口: 防抖后重扫 (重扫动作里自带权限与播放页守卫)。</summary>
        internal void OnMediaStoreChanged()
        {
            _uiHandler.RemoveCallbacks(_mediaRescanRun!);
            _uiHandler.PostDelayed(_mediaRescanRun!, MediaChangeDebounceMs);
        }

        internal void StartScan()
        {
            _scanCts?.Cancel();
            _scanCts = new CancellationTokenSource();
            var token = _scanCts.Token;
            _videos.Clear(); _filtered.Clear();
            _adapter?.NotifyDataSetChanged();
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    _scanGate.Wait(token);
                    try { ScanViaMediaStore(token); }
                    catch (OperationCanceledException) { /* 用户取消扫描，正常收尾 */ }
                    catch (Exception ex)
                    {
                        RunOnUiThread(() => _status.Text = $"扫描出了问题: {ex.Message}。点这条文字重试。");
                    }
                    finally { _scanGate.Release(); }
                }
                catch (OperationCanceledException) { /* 等闸时被取消，正常收尾 */ }
            });
        }

        /// <summary>用系统媒体库扫描视频 (只需媒体读取权限, 无需所有文件访问)。
        /// 全程带取消令牌: 被更新的扫描接替时, 旧扫描立即退出, 不再碰共享集合。</summary>
        private void ScanViaMediaStore(CancellationToken token)
        {
            string[] proj =
            {
                MediaStore.Video.Media.InterfaceConsts.Id,
                MediaStore.Video.Media.InterfaceConsts.DisplayName,
                MediaStore.Video.Media.InterfaceConsts.Data,
                MediaStore.Video.Media.InterfaceConsts.Size,
                MediaStore.Video.Media.InterfaceConsts.DateModified,
            };
            var found = new List<VideoItem>();
            var uris = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
            token.ThrowIfCancellationRequested();
            using var cursor = ContentResolver!.Query(MediaStore.Video.Media.ExternalContentUri!, proj, null, null,
                MediaStore.Video.Media.InterfaceConsts.DateModified + " DESC");
            if (cursor != null)
            {
                while (cursor.MoveToNext())
                {
                    token.ThrowIfCancellationRequested();
                    var path = cursor.GetString(2) ?? "";
                    if (path.Length == 0) continue;
                    // 只保留真正的视频文件: 个别机型的媒体库会把图片等杂项混进视频库
                    var ext = System.IO.Path.GetExtension(path);
                    if (!FileSystemVideoSource.VideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;
                    // 数据卫生: 藏起来的视频 (点目录/点文件/.nomedia) 不混进普通列表
                    if (PathHiding.IsHiddenPath(path)) continue;
                    found.Add(new VideoItem
                    {
                        Path = path,
                        SizeBytes = cursor.GetLong(3),
                        Modified = DateTimeOffset.FromUnixTimeSeconds(cursor.GetLong(4)).LocalDateTime,
                    });
                    // 记录媒体库 Uri, 供删除时走系统确认流程
                    uris[path] = ContentUris.WithAppendedId(MediaStore.Video.Media.ExternalContentUri!, cursor.GetLong(0));
                }
            }
            if (token.IsCancellationRequested) return; // 已被新扫描接替, 结果作废
            RunOnUiThread(() =>
            {
                if (token.IsCancellationRequested) return; // 双保险: 排队的界面回调也要作废
                _mediaUris.Clear();
                foreach (var kv in uris) _mediaUris[kv.Key] = kv.Value;
                foreach (var v in found)
                {
                    _videos.Add(v);
                    _filtered.Add(v);
                }
                RebuildFiltered();
                _status.Text = found.Count == 0
                    ? "没找到视频。可以点右上角菜单换扫描目录, 或检查是否给了权限。"
                    : $"扫描完成: {found.Count} 个视频";
                // 首扫落空补扫: 媒体库索引晚于启动时 (云测实证), 隔几秒自动重试, 上限内不放弃
                if (found.Count == 0 && MediaPermissionGranted && !_inPlayer && _emptyScanRetries < EmptyScanRetryMax)
                {
                    _emptyScanRetries++;
                    _uiHandler.RemoveCallbacks(_mediaRescanRun!);
                    _uiHandler.PostDelayed(_mediaRescanRun!, EmptyScanRetryDelayMs);
                }
                else if (found.Count > 0)
                {
                    _emptyScanRetries = 0;
                }
                PreloadThumbs(0, 24);   // v3.13 扫描完先预解首批预览图, 用户一进列表就有图
            });
        }

        // ================= 多选删除 (系统确认 + 回收站) =================

        private static long SizeOf(string p)
        {
            try { var fi = new System.IO.FileInfo(p); return fi.Exists ? fi.Length : 0; }
            catch { return 0; }
        }

        /// <summary>删除文件: 媒体库里的视频走系统删除确认 (确认后进系统相册回收站, 可找回);
        /// 应用自己的文件 (隐藏目录等) 后台直接删。文件 IO 全部后台线程, 系统确认弹窗必须主线程发起。</summary>
        internal void DeleteFiles(List<string> paths)
        {
            var pendingPaths = new List<string>();
            var pendingUris = new List<Uri>();
            var own = new List<string>();
            foreach (var p in paths)
            {
                if (_mediaUris.TryGetValue(p, out var u)) { pendingPaths.Add(p); pendingUris.Add(u); }
                else own.Add(p);
            }

            // 应用自有文件: 无需系统确认, 后台直接删
            if (own.Count > 0)
            {
                var ownCopy = own.ToList();
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    foreach (var p in ownCopy)
                    {
                        try { if (System.IO.File.Exists(p)) System.IO.File.Delete(p); } catch (Exception ex) { AppLog.W($"[safe] 删除文件失败 {p}: {ex.Message}"); }
                    }
                    RunOnUiThread(() => RemoveFromLists(ownCopy));
                });
            }

            // 媒体库文件: 弹系统确认, 用户点头后系统把它们放进相册回收站
            if (pendingUris.Count > 0)
            {
                _pendingDeletePaths = pendingPaths;
                try
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(30))
                    {
                        var pi = MediaStore.CreateDeleteRequest(ContentResolver!, pendingUris)!;
                        StartIntentSenderForResult(pi.IntentSender!, 42, null, 0, 0, 0);
                    }
                    else
                    {
                        // API 30 以下无系统删除确认: 后台直接删文件
                        var ownCopy = pendingPaths.ToList();
                        _ = System.Threading.Tasks.Task.Run(() =>
                        {
                            foreach (var p in ownCopy)
                            {
                                try { if (System.IO.File.Exists(p)) System.IO.File.Delete(p); }
                                catch (Exception ex) { AppLog.W($"删除失败: {System.IO.Path.GetFileName(p)} {ex.GetType().Name} {ex.Message}"); }
                            }
                            RunOnUiThread(() => RemoveFromLists(ownCopy));
                        });
                    }
                }
                catch (Exception ex)
                {
                    _pendingDeletePaths = null;
                    TaoUi.Toast(this, $"删除没发起成: {ex.Message}。可以到系统文件管理器里删。", long_: true);
                }
            }
        }

        internal void RemoveFromLists(List<string> paths)
        {
            var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            _videos.RemoveAll(v => set.Contains(v.Path));
            _filtered.RemoveAll(v => set.Contains(v.Path));
            foreach (var p in paths) _mediaUris.Remove(p);
            _adapter.NotifyDataSetChanged();
            _status.Text = _filtered.Count == 0 ? "列表空了" : $"剩 {_filtered.Count} 个视频";
        }

        // ================= 菜单与设置 =================

        /// <summary>关于 (v3.13): 右上设置钮的菜单卡片里呼出</summary>
        internal void ShowAbout()
        {
            TaoPopup.ShowMessage(this, "关于",
                "TaoPlay v3.13（安卓重做版）\n本地视频播放\n支持断点续播、音轨切换与倍速\n\n太极 · 播放 —— 道法自然，尽收眼底。",
                new (string, Action?, bool)[] { ("好的", null, false) });
        }

        /// <summary>主页菜单卡片 (v3.10): 从设置钮下方右对齐弹出, 带图标按常用性排列;
        /// 排列/最近优先/重扫/画质增强/关于全在这里, 右上角只留主题与设置两钮</summary>
        internal void ShowHomeMenu()
        {
            var s = AppSettings.Current;
            TaoPopup.ShowMenu(this, _settingsBtn!, new (IconKind, string, Action)[]
            {
                (CurrentSortIcon(), "排列方式", ToggleGalleryMode),
                (IconKind.Recent, $"最近优先 · {(s.RecentFirst ? "开" : "关")}", ToggleRecentFirst),
                (IconKind.Theme, $"主题跟随系统 · {(s.ThemeFollowSystem ? "开" : "关")}", ToggleThemeFollowSystem),
                (IconKind.Refresh, "重扫媒体库", StartScan),
                (IconKind.Info, "关于", ShowAbout),
            }, belowLeft: true, belowRight: true);
        }

        // ================= 通用小工具 =================

        internal static string FormatMs(long ms)
        {
            var t = TimeSpan.FromMilliseconds(ms);
            return $"{(int)t.TotalMinutes:D2}:{t.Seconds:D2}";
        }

        /// <summary>黑匣子: 任何崩溃都写入应用日志目录, 供排查</summary>
        internal void SaveCrash(Exception? ex)
        {
            try
            {
                var dir = new Java.IO.File(GetExternalFilesDir(null), "logs");
                dir.Mkdirs();
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir.AbsolutePath, "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt"),
                    DateTime.Now + "\n" + ex);
            }
            catch (Exception ex2) { AppLog.W($"[safe] 崩溃日志落盘失败: {ex2.Message}"); }
        }
    }
}
