using System;
using System.Collections.Generic;
using System.Linq;
using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Provider;
using Android.Text;
using Android.Views;
using Android.Widget;
using TaoPlay.Phone.Bll;
using TaoPlay.Phone.Model;

namespace TaoPlay.Phone
{
    /// <summary>TaoPlay 手机版 — 主页 (partial): 品牌头 / 状态 / 搜索 / 视频列表 / 多选删除栏。</summary>
    public partial class MainActivity
    {
        // ---- 主页控件 ----
        private EditText _searchInput = null!;

        /// <summary>建根布局与主页; 播放页与浮层由另外两个 partial 补齐。</summary>
        private void BuildHome()
        {
            _root = new FrameLayout(this) { Background = new ColorDrawable(TaoTheme.Bg) };

            _homePanel = new LinearLayout(this) { Orientation = Orientation.Vertical, Background = new ColorDrawable(TaoTheme.Bg) };
            _homePanel.SetPadding(TaoUi.Dp(this, 20), TaoUi.StatusBarHeight(this) + TaoUi.Dp(this, 8), TaoUi.Dp(this, 20), 0);
            // v25.3 (老板令「列表页内容避让状态栏」): 状态栏全透明后内容直铺到状态栏底下,
            // 静态资源高度在部分机型不准——挂真实 inset 监听, 按系统实报下移内容区。
            _homePanel.SetOnApplyWindowInsetsListener(new HomeInsetsListener(this));
            _root.AddView(_homePanel, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

            // ---- 品牌行: 品牌图标 + 软件名 (纯展示) + 右上两钮 (主题/设置, v3.10 其余功能收进设置钮的菜单卡片) ----
            var titleRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            titleRow.SetGravity(GravityFlags.CenterVertical);

            // v21 (老板令「真实图标+左对齐」): 品牌改真实自绘图标 (同套 IconView 体系, 不再用文字凑),
            // 方块贴齐内容左缘 —— 48dp 命中区居中曾让图标比下方内容缩进 10dp, 现命中区收窄到方块本身
            // v24 ⑨ (老板令「真实图标也没有接上」): 品牌位直接接桌面同款真实图标 (太极八卦, 包内已有),
            // 不再用临时画的圆底播放三角; 图标本体自带圆角白底, 不再叠色块。
            var brandHit = new FrameLayout(this) { Clickable = false };
            var brand = new ImageView(this);
            brand.SetImageResource(Resource.Mipmap.appicon);
            brandHit.AddView(brand, new FrameLayout.LayoutParams(TaoUi.Dp(this, 27), TaoUi.Dp(this, 27), GravityFlags.Center));
            titleRow.AddView(brandHit, TaoUi.Dp(this, 27), TaoUi.Dp(this, 48));

            var title = new TextView(this) { Text = "TaoPlay", TextSize = TaoUi.Sp(this, 22), Typeface = Typeface.DefaultBold };
            title.SetTextColor(TaoTheme.TextMain);
            title.SetMaxLines(1);
            title.Ellipsize = TextUtils.TruncateAt.End;
            title.SetPadding(TaoUi.Dp(this, 8), TaoUi.Dp(this, 12), TaoUi.Dp(this, 6), TaoUi.Dp(this, 12));
            titleRow.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            // 右上两钮 (v3.10): 最近优先/重扫/排列/关于全部收进设置钮的菜单卡片, 品牌行还给品牌
            AddHeaderIcon(titleRow, IconKind.Theme, CycleTheme, ref _themeBtn);
            AddHeaderIcon(titleRow, IconKind.Gear, ShowHomeMenu, ref _settingsBtn);
            _homePanel.AddView(titleRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            // ---- 状态行: 点状态行可重试授权/重扫 ----
            _status = new TextView(this) { Text = "正在准备…", TextSize = TaoUi.Sp(this, 13) };
            _status.SetTextColor(TaoTheme.TextSub);
            _status.SetPadding(0, TaoUi.Dp(this, 8), 0, TaoUi.Dp(this, 4));
            _status.Click += (s, e) => { if (!MediaPermissionGranted) RequestStorageAccess(); else StartScan(); };
            _homePanel.AddView(_status, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            // ---- 搜索框: 实时过滤媒体库 ----
            _searchInput = TaoUi.MakeInput(this, "搜索视频名称…");
            _searchInput.TextChanged += (s, e) =>
            {
                _filterKw = e.Text?.ToString() ?? "";
                RebuildFiltered();
            };
            _homePanel.AddView(_searchInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            { TopMargin = TaoUi.Dp(this, 14) });

            // ---- 视频列表 ----
            _adapter = new VideoAdapter(this);
            _list = new ListView(this)
            {
                Adapter = _adapter,
                Divider = new ColorDrawable(TaoTheme.Stroke),
                DividerHeight = 0,   // v3.3 卡片化: 行与行之间用卡片留白分隔, 不再画细线
            };
            // 滚动条与列表线互不干扰: 滚动条画到右侧留白槽里 (v3.12 加宽到 14dp), 不再压住卡片
            _list.ScrollBarStyle = ScrollbarStyles.OutsideOverlay;
            _list.SetPadding(0, 0, TaoUi.Dp(this, 14), 0);
            // v3.7 缩略图提速: 手指拖动/惯性快滑时暂停解码, 停稳再把屏幕里的行补上 —— 滚动不再被解码拖卡
            _list.ScrollStateChanged += (s, e) =>
            {
                _thumbPaused = e.ScrollState != global::Android.Widget.ScrollState.Idle;
                if (!_thumbPaused) RefreshVisibleThumbs();
            };
            // 行点击/长按都在 HomeRow 里处理, 列表不再接管单击
            // v21 (老板真机「列表与搜索框间距过小」): 原列表与搜索框零间距, 补 12dp 上边距
            _homePanel.AddView(_list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 1f) { TopMargin = TaoUi.Dp(this, 12) });

            ApplyHomePadding();   // v25.3: 重建界面 (换主题) 后按最近一次 inset 重落列表页避让
        }

        // v25.3 (老板令「列表页内容避让状态栏」): 主页与抽屉两个列表页按真实系统栏 inset 下移内容,
        // 不再赌静态资源高度 (部分机型不准)。inset 来自系统回调, 未收到前现读/静态高度兜底。
        internal void OnHomeInset(int insetTop)
        {
            _homeInsetTop = insetTop;
            ApplyHomePadding();
        }

        private void ApplyHomePadding()
        {
            int insetTop = _homeInsetTop;
            if (insetTop < 0) insetTop = ReadSystemBarTopInset();          // 尚未收到回调时现读一次
            if (insetTop <= 0) insetTop = TaoUi.StatusBarHeight(this);     // 再兜底静态高度
            _homePanel?.SetPadding(TaoUi.Dp(this, 20), insetTop + TaoUi.Dp(this, 8), TaoUi.Dp(this, 20), 0);
            if (_drawerCol != null)
            {
                int pad = TaoUi.Dp(this, 14);
                _drawerCol.SetPadding(pad, pad + Math.Max(insetTop, 0), pad, pad);
            }
        }

        /// <summary>v25.3 主页 inset 监听: 系统派发 inset 变化时动态重落列表页避让。存字段防 GC。</summary>
        internal sealed class HomeInsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
        {
            private readonly MainActivity _a;
            public HomeInsetsListener(MainActivity a) { _a = a; }
            public WindowInsets OnApplyWindowInsets(View? v, WindowInsets? insets)
            {
                int top = 0;
                if (insets != null)
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(30))
                        top = insets.GetInsets(WindowInsets.Type.SystemBars())?.Top ?? 0;
                    else top = insets.SystemWindowInsetTop;
                }
                _a.OnHomeInset(top);
                return insets!;
            }
        }

        /// <summary>浮层: 主页提示条 / 批量操作栏 (盖在最上层)。</summary>
        private void BuildOverlayPanels()
        {
            // v25.2 (老板令「状态栏用全透明而不是主题色」): v25.1 的系统条带整条拆掉——
            // 状态栏区域不加任何底色, 系统状态栏图标直接浮在应用内容上 (edge-to-edge 本就透明),
            // 主页透出主题底、播放页透出画面, 不再有任何色带。

            // 主页浮动提示条 (snackbar 风格: 挂根布局底部, 不挤进排版流)
            _homeHint = new TextView(this)
            {
                TextSize = TaoUi.Sp(this, 14),
                Visibility = ViewStates.Gone,
                Gravity = GravityFlags.Center,
            };
            _homeHint.SetTextColor(TaoTheme.Bg);
            var hintBg = new GradientDrawable();
            hintBg.SetCornerRadius(TaoUi.Dp(this, 22));
            hintBg.SetColor(TaoTheme.TextMain);
            _homeHint.Background = hintBg;
            _homeHint.SetPadding(TaoUi.Dp(this, 22), TaoUi.Dp(this, 10), TaoUi.Dp(this, 22), TaoUi.Dp(this, 10));
            _homeHint.Elevation = 6;
            _homeHint.Click += (s, e) => _homeHint.Visibility = ViewStates.Gone;   // 提示条点一下就收走, 不再承担撤销入口
            _root.AddView(_homeHint, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom | GravityFlags.CenterHorizontal)
            { BottomMargin = TaoUi.Dp(this, 90) });

            // 批量操作栏 (多选时出现)
            _batchBar = new LinearLayout(this) { Orientation = Orientation.Horizontal, Visibility = ViewStates.Gone };
            _batchBar.SetGravity(GravityFlags.CenterVertical);
            _batchBar.SetBackgroundColor(TaoTheme.Face);
            _batchBar.SetPadding(TaoUi.Dp(this, 18), TaoUi.Dp(this, 8), TaoUi.Dp(this, 18), TaoUi.Dp(this, 8));
            _batchBar.Elevation = 6;
            _selCount = new TextView(this) { Text = "勾选要删除的视频", TextSize = TaoUi.Sp(this, 14) };
            _selCount.SetTextColor(TaoTheme.TextMain);
            _batchBar.AddView(_selCount, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            _batchBar.AddView(BatchBtn("全选", TaoTheme.TextMain, BatchToggleAll),
                              new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            _batchBar.AddView(BatchBtn("反选", TaoTheme.TextMain, BatchInvert),
                              new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            var del = BatchBtn("删除", DangerColor(), DeleteSelected);
            del.SetPadding(TaoUi.Dp(this, 18), TaoUi.Dp(this, 6), TaoUi.Dp(this, 18), TaoUi.Dp(this, 6));
            _batchBar.AddView(del, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            _batchBar.AddView(BatchBtn("取消", TaoTheme.TextSub, ExitSelectMode),
                              new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            _root.AddView(_batchBar, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom));

            BuildDrawer();   // v23: 高透抽屉列表 (竖屏右缘左滑呼出)
        }

        // ================= 高透抽屉列表 (v23, 老板令「竖屏右缘左滑呼出同款列表页」) =================

        private FrameLayout? _drawerOverlay;
        private FrameLayout? _drawerPanel;
        private LinearLayout? _drawerCol;   // v25.3: 存字段, 状态栏 inset 变化时同步下移抽屉内容
        private EditText? _drawerSearch;
        private ListView? _drawerList;
        private DrawerAdapter? _drawerAdapter;
        private bool _drawerShown;

        /// <summary>构建抽屉: 高透玻璃面板 (跟主题) 从右侧滑入, 搜索框+视频列表 (小预览图+恒定行高+跑马灯文件名)。</summary>
        private void BuildDrawer()
        {
            _drawerOverlay = new FrameLayout(this) { Visibility = ViewStates.Gone };
            _drawerOverlay.SetBackgroundColor(Color.Argb(90, 0, 0, 0));
            _drawerOverlay.Click += (s, e) => HideDrawerList();   // 点面板外面收回
            _root.AddView(_drawerOverlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

            _drawerPanel = new FrameLayout(this);
            var panelBg = new GradientDrawable();
            // v24 ④ (老板令「抽屉改左缘往右滑」): 面板从左滑入, 圆角翻到右侧
            panelBg.SetCornerRadii(new float[] { 0, 0, TaoUi.Dp(this, 28), TaoUi.Dp(this, 28), TaoUi.Dp(this, 28), TaoUi.Dp(this, 28), 0, 0 });
            panelBg.SetColor(FunctionalColors.DarkGlassFill());
            panelBg.SetStroke(Math.Max(1, TaoUi.Dp(this, 1)), FunctionalColors.DarkGlassStroke());
            _drawerPanel.Background = panelBg;
            _drawerPanel.Elevation = 8;
            // v24 ④ (老板令「竖屏全屏宽, 横屏=竖屏宽度」): 宽度不跟横屏放大, 恒按短边
            _drawerOverlay.AddView(_drawerPanel, new FrameLayout.LayoutParams(DrawerWidth(), ViewGroup.LayoutParams.MatchParent, GravityFlags.Start));

            var col = new LinearLayout(this) { Orientation = Orientation.Vertical };
            _drawerCol = col;   // v25.3: 状态栏 inset 避让落点
            var pad = TaoUi.Dp(this, 14);
            col.SetPadding(pad, pad + Math.Max(_homeInsetTop, 0), pad, pad);

            var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            head.SetGravity(GravityFlags.CenterVertical);
            var title = new TextView(this) { Text = "视频列表", TextSize = TaoUi.Sp(this, 17), Typeface = Typeface.DefaultBold };
            title.SetTextColor(TaoTheme.TextMain);
            head.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            var close = new TextView(this) { Text = "✕", TextSize = TaoUi.Sp(this, 18), Gravity = GravityFlags.Center, Clickable = true };
            close.SetTextColor(TaoTheme.TextMain);
            close.SetPadding(TaoUi.Dp(this, 12), TaoUi.Dp(this, 6), TaoUi.Dp(this, 4), TaoUi.Dp(this, 6));
            close.Click += (s, e) => HideDrawerList();
            head.AddView(close, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            col.AddView(head);

            _drawerSearch = TaoUi.MakeInput(this, "搜索视频名称…");
            _drawerSearch.TextChanged += (s, e) =>
            {
                _filterKw = e.Text?.ToString() ?? "";
                RebuildFiltered();
            };
            col.AddView(_drawerSearch, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            { TopMargin = TaoUi.Dp(this, 12) });

            _drawerAdapter = new DrawerAdapter(this);
            _drawerList = new ListView(this)
            {
                Adapter = _drawerAdapter,
                Divider = null,
                DividerHeight = 0,
                ScrollBarStyle = ScrollbarStyles.OutsideOverlay,
            };
            _drawerList.ScrollStateChanged += (s, e) =>
            {
                _thumbPaused = e.ScrollState != global::Android.Widget.ScrollState.Idle;
                if (!_thumbPaused) RefreshVisibleThumbs();
            };
            col.AddView(_drawerList, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, 1f)
            { TopMargin = TaoUi.Dp(this, 10) });

            _drawerPanel.AddView(col, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        }

        /// <summary>v24 ④: 抽屉宽度——竖屏=全屏宽, 横屏=竖屏 (短边) 宽度, 不跟横屏放大。</summary>
        private int DrawerWidth()
        {
            var m = Resources!.DisplayMetrics!;
            int shortEdge = Math.Min(m.WidthPixels, m.HeightPixels);
            return m.WidthPixels <= m.HeightPixels ? m.WidthPixels : shortEdge;
        }

        /// <summary>呼出抽屉 (左缘往右滑, 横竖屏统一): 玻璃跟主题, 面板从左滑入。</summary>
        internal void ShowDrawerList()
        {
            if (_drawerOverlay == null || _drawerShown) return;
            _drawerShown = true;
            // 每次呼出重取玻璃 (换肤后不残留旧色)
            var panelBg = new GradientDrawable();
            panelBg.SetCornerRadii(new float[] { 0, 0, TaoUi.Dp(this, 28), TaoUi.Dp(this, 28), TaoUi.Dp(this, 28), TaoUi.Dp(this, 28), 0, 0 });
            panelBg.SetColor(FunctionalColors.DarkGlassFill());
            panelBg.SetStroke(Math.Max(1, TaoUi.Dp(this, 1)), FunctionalColors.DarkGlassStroke());
            _drawerPanel!.Background = panelBg;
            _drawerSearch!.Text = _filterKw;   // 与主页搜索词同步
            _drawerAdapter!.NotifyDataSetChanged();
            _drawerOverlay.Visibility = ViewStates.Visible;
            // v24 ④: 从左滑入——未量宽前按计算宽兜底
            int w = _drawerPanel.Width > 0 ? _drawerPanel.Width : DrawerWidth();
            _drawerPanel.TranslationX = -w;
            _drawerPanel.Animate()!.TranslationX(0).SetDuration(220);
        }

        /// <summary>收抽屉: 点外面/点关闭/点文件起播/左缘再滑都走这里。</summary>
        internal void HideDrawerList()
        {
            if (_drawerOverlay == null || !_drawerShown) return;
            _drawerShown = false;
            _drawerSearch!.ClearFocus();
            int w = _drawerPanel!.Width > 0 ? _drawerPanel.Width : DrawerWidth();
            _drawerPanel!.Animate()!.TranslationX(-w).SetDuration(180)
                .WithEndAction(new Java.Lang.Runnable(() => { if (!_drawerShown) _drawerOverlay!.Visibility = ViewStates.Gone; }));
        }

        /// <summary>抽屉小行: 预览图 72×42dp 恒定行高 + 等比完整显示; 文件名单行跑马灯 (播放页标题同款)。</summary>
        internal View BuildDrawerRow()
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(TaoUi.Dp(this, 10), TaoUi.Dp(this, 6), TaoUi.Dp(this, 10), TaoUi.Dp(this, 6));

            var thumb = new ImageView(this) { Background = new ColorDrawable(TaoTheme.TextSub) };   // v25 ④: 占位底加深 (Stroke 天青档太淡), 载图前清晰可辨
            thumb.SetScaleType(ImageView.ScaleType.CenterCrop);   // v25 (老板令「预览图就是卡片」): 等比铺满整个框不露底色边, 宽度跟比例走
            var thumbBg = new GradientDrawable();
            thumbBg.SetColor(TaoTheme.TextSub);
            thumbBg.SetCornerRadius(TaoUi.Dp(this, 10));
            thumb.Background = thumbBg;
            thumb.OutlineProvider = ViewOutlineProvider.Background;
            thumb.ClipToOutline = true;
            row.AddView(thumb, new LinearLayout.LayoutParams(TaoUi.Dp(this, 72), TaoUi.Dp(this, 42)));

            var tc = new LinearLayout(this) { Orientation = Orientation.Vertical };
            tc.SetPadding(TaoUi.Dp(this, 10), 0, 0, 0);
            var name = new TextView(this) { TextSize = TaoUi.Sp(this, 14) };
            name.SetTextColor(TaoTheme.TextMain);
            name.SetSingleLine(true);
            name.Ellipsize = TextUtils.TruncateAt.Marquee;   // v23: 显示不完整就循环滚动
            name.SetMarqueeRepeatLimit(-1);
            var size = new TextView(this) { TextSize = TaoUi.Sp(this, 11) };
            size.SetTextColor(TaoTheme.TextSub);
            tc.AddView(name);
            tc.AddView(size);
            row.AddView(tc, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            return row;
        }

        /// <summary>抽屉列表适配器: 数据与主页同源 (_filtered), 行样式独立小尺寸。</summary>
        internal class DrawerAdapter : BaseAdapter<VideoItem>
        {
            private readonly MainActivity _act;
            public DrawerAdapter(MainActivity act) { _act = act; }
            public override VideoItem this[int position] => _act._filtered[position];
            public override int Count => _act._filtered.Count;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var item = _act._filtered[position];
                LinearLayout row;
                ImageView thumb;
                TextView name, size;
                if (convertView is LinearLayout hr)
                {
                    row = hr;
                    thumb = (ImageView)row.GetChildAt(0)!;
                    var tc = (LinearLayout)row.GetChildAt(1)!;
                    name = (TextView)tc.GetChildAt(0)!;
                    size = (TextView)tc.GetChildAt(1)!;
                }
                else
                {
                    row = (LinearLayout)_act.BuildDrawerRow();
                    thumb = (ImageView)row.GetChildAt(0)!;
                    var tc = (LinearLayout)row.GetChildAt(1)!;
                    name = (TextView)tc.GetChildAt(0)!;
                    size = (TextView)tc.GetChildAt(1)!;
                    row.Clickable = true;
                    row.Click += (s, e) =>
                    {
                        var p = (string)((LinearLayout)s!).Tag!;
                        var pos = _act._filtered.FindIndex(v => v.Path == p);
                        if (pos < 0) return;
                        _act.HideDrawerList();
                        _act.ShowPlayer(true);
                        _act._host.PlayList(_act._filtered, pos);
                    };
                }
                row.Tag = item.Path;
                name.Text = item.Name;
                name.Selected = true;   // 跑马灯滚动需选中态
                size.Text = item.SizeText;
                thumb.Tag = item.Path;
                lock (_act._thumbLock)
                {
                    if (_act._thumbs.TryGetValue(item.Path, out var ready)) { thumb.SetImageBitmap(ready); _act.ApplyThumbAspect(thumb, ready, 42); }
                    else { thumb.SetImageBitmap(null); _act.ApplyThumbAspect(thumb, null, 42); _act.LoadThumb(item.Path, thumb); }
                }
                return row;
            }
        }


        /// <summary>危险操作色: 功能色统一从 FunctionalColors 取 (全应用唯一写字面色的地方)。</summary>
        private static Color DangerColor() => FunctionalColors.Danger();

        private TextView BatchBtn(string text, Color color, Action click)
        {
            var b = new TextView(this) { Text = text, TextSize = TaoUi.Sp(this, 15), Gravity = GravityFlags.Center };
            b.SetTextColor(color);
            b.SetPadding(TaoUi.Dp(this, 18), TaoUi.Dp(this, 10), TaoUi.Dp(this, 18), TaoUi.Dp(this, 10));
            b.Click += (s, e) => click();
            if (text == "全选") _selAllBtn = b;
            return b;
        }

        /// <summary>主页提示: 默认显示 3 秒后自动隐藏, 连续提示时重新计时</summary>
        internal void ShowHomeHint(string? text = null, long ms = 3000)
        {
            if (text != null) _homeHint.Text = text;
            _homeHint.Visibility = ViewStates.Visible;
            if (_homeHintRun != null) _uiHandler.RemoveCallbacks(_homeHintRun);
            _homeHintRun = new Java.Lang.Runnable(() => _homeHint.Visibility = ViewStates.Gone);
            _uiHandler.PostDelayed(_homeHintRun, ms);
        }

        // ================= 右上角图标钮与开关 =================

        /// <summary>当前排列模式对应的图标: 图文=四宫格, 紧凑=三条线 (现在是哪种显示哪种)</summary>
        internal IconKind CurrentSortIcon() => _galleryMode ? IconKind.Grid : IconKind.Sort;

        /// <summary>右上角图标钮 (v3.10 回到大尺寸): 图标 27dp / 命中 48dp, 只剩主题/设置两枚; 随主题取色</summary>
        private void AddHeaderIcon(LinearLayout row, IconKind kind, Action click, ref IconView? slot)
        {
            var btn = TaoUi.MakeIcon(this, kind, 27, TaoTheme.TextMain);
            int pad = TaoUi.Dp(this, (48 - 27) / 2f);
            btn.SetPadding(pad, pad, pad, pad);   // 图标画在 27dp 方寸里, 命中区仍是整格 48dp
            btn.Click += (s, e) => click();
            slot = btn;
            row.AddView(btn, TaoUi.Dp(this, 48), TaoUi.Dp(this, 48));
        }

        /// <summary>最近播放优先开关 (v3.9 从设置上收右上角): 点一下切换, 列表立刻重排</summary>
        private void ToggleRecentFirst()
        {
            var s = AppSettings.Current;
            s.RecentFirst = !s.RecentFirst;
            SaveSettingsSafe();
            RebuildFiltered();
            TaoUi.Toast(this, s.RecentFirst ? "最近播过的排在前面" : "已恢复默认排序");
        }

        /// <summary>排列切换: 图文/紧凑两种列表样式 (v3.10 起入口在设置钮的菜单卡片)</summary>
        private void ToggleGalleryMode()
        {
            _galleryMode = !_galleryMode;
            AppSettings.Current.GalleryMode = _galleryMode;   // v3.18.2 落盘, 重启后保持
            SaveSettingsSafe();
            _adapter.NotifyDataSetChanged();
            TaoUi.Toast(this, _galleryMode ? "图文排列" : "紧凑排列");
        }

        /// <summary>主题切换: 点一下换下一象, 落盘后原位重绘 (v3.13 只重画样式, 不再 Recreate 动列表数据)。
        /// v25.1 (老板令「主题跟随系统」): 手动换象即视为接管, 自动关掉跟随系统, 选哪象就钉哪象。</summary>
        private void CycleTheme()
        {
            var s = AppSettings.Current;
            string[] themeNames = { "水墨", "天青", "墨夜" };
            var next = (s.TaoThemeId + 1) % 3;
            s.TaoThemeId = next;
            s.ThemeMode = themeNames[next];
            bool wasFollow = s.ThemeFollowSystem;
            if (wasFollow) s.ThemeFollowSystem = false;   // 手动接管: 不再被系统深浅色带跑
            SaveSettingsSafe();
            TaoTheme.Apply(next);
            ReapplyTheme();
            TaoUi.Toast(this, wasFollow ? $"已换{themeNames[next]}象 (跟随系统已关)" : $"已换{themeNames[next]}象");
        }

        /// <summary>v25.1 系统当前是否深色模式 (读系统深浅色配置, 与应用主题无关)。
        /// 原生常量: UI_MODE_NIGHT_MASK=0x30 / UI_MODE_NIGHT_YES=0x20。</summary>
        internal bool IsSystemDark() =>
            ((int)Resources!.Configuration!.UiMode & 0x30) == 0x20;

        /// <summary>v25.1 (老板令「主题跟随系统」): 菜单开关。开=系统浅色→水墨/系统深色→墨夜, 当场生效;
        /// 关=钉在当前象, 系统深浅色不再带跑。</summary>
        private void ToggleThemeFollowSystem()
        {
            var s = AppSettings.Current;
            s.ThemeFollowSystem = !s.ThemeFollowSystem;
            SaveSettingsSafe();
            if (s.ThemeFollowSystem)
            {
                int want = TaoTheme.FollowSystemId(IsSystemDark());
                TaoTheme.Apply(want);
                ReapplyTheme();
                TaoUi.Toast(this, IsSystemDark() ? "跟随系统: 已切墨夜" : "跟随系统: 已切水墨");
            }
            else
            {
                ReapplyTheme();   // 菜单行文案要刷新, 主题不动
                TaoUi.Toast(this, "跟随系统: 已关, 钉住当前象");
            }
        }

        // ================= 列表与过滤 =================

        /// <summary>按当前搜索词重建过滤列表 (排序设置变化/扫描完成/撤销删除后也走这里)</summary>
        internal void RebuildFiltered()
        {
            var src = new List<VideoItem>(_videos);
            if (AppSettings.Current.RecentFirst)
                PlaybackHistory.SortRecentFirst(src, AppSettings.Current.Recent);
            _filtered.Clear();
            var kw = _filterKw;
            foreach (var v in src)
                if (kw == "" || v.Name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    _filtered.Add(v);
            _adapter.NotifyDataSetChanged();
            _drawerAdapter?.NotifyDataSetChanged();   // v23: 抽屉列表与主页同源, 过滤变化同步刷
            WarmThumbsInBackground(src);   // v3.16: 数据就绪即后台预热, 首次进列表也命中缓存毫秒级回贴
        }

        // v3.16 预览毫秒级: 已排队预热过的路径 (预热只排一遍, 解码去重/限流在 DecodeThumb 内)
        private readonly System.Collections.Generic.HashSet<string> _thumbWarmed = new();
        private bool _thumbWarmQueued;

        /// <summary>后台全量预热: 列表数据就绪就逐个排队解码落盘缓存 (低优先级线程, 闸门限流+滚动停车不受影响);
        /// 用户滑到哪都有缓存, 首次/多次进列表都毫秒级出图。</summary>
        private void WarmThumbsInBackground(List<VideoItem> snapshot)
        {
            if (_thumbWarmQueued) return;
            var queue = new List<string>();
            foreach (var v in snapshot)
            {
                lock (_thumbLock) { if (_thumbWarmed.Contains(v.Path)) continue; }
                queue.Add(v.Path);
            }
            if (queue.Count == 0) return;
            _thumbWarmQueued = true;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    foreach (var p in queue)
                    {
                        lock (_thumbLock)
                        {
                            if (_thumbWarmed.Contains(p)) continue;
                            _thumbWarmed.Add(p);
                        }
                        _ = DecodeThumb(p);   // 闸门 3 路并发消化, 可见行与预热同队
                    }
                }
                finally { _thumbWarmQueued = false; }
            });
        }

        // ---- 多选 ----

        /// <summary>行点按: 多选模式切换勾选, 否则播放</summary>
        internal void OnRowTap(HomeRow row)
        {
            var path = row.Tag?.ToString();
            if (path == null) return;
            if (_selectMode)
            {
                if (!_selected.Add(path)) _selected.Remove(path);
                UpdateBatchBar();
                _adapter.NotifyDataSetChanged();
                return;
            }
            var pos = _filtered.FindIndex(v => v.Path == path);
            if (pos < 0) return;
            // v3.11: 先亮出播放页让画面出口挂稳, 再起播 —— 防止流先出、画面黑着
            ShowPlayer(true);
            _host.PlayList(_filtered, pos);
            // v3.21.0: 增强入队统一由 CurrentPathChanged 触发, 覆盖上下曲/自动连播/外部点播全部换片路径
        }

        /// <summary>行长按: 卡片菜单选动作 —— 播放 / 进入多选</summary>
        internal void OnRowLongPress(HomeRow row)
        {
            if (row.Tag == null) return;
            var path = row.Tag.ToString()!;
            var name = System.IO.Path.GetFileName(path);
            TaoPopup.ShowMenu(this, row,
                new (string, Action)[]
                {
                    ("立即播放", () => { var pos = _filtered.FindIndex(v => v.Path == path); if (pos >= 0) { _host.PlayList(_filtered, pos); ShowPlayer(true); } }),
                    ("进入多选", () =>
                    {
                        EnterSelectMode();
                        _selected.Add(path);
                        UpdateBatchBar();
                        _adapter.NotifyDataSetChanged();
                        ShowHomeHint("已进入多选");
                    }),
                },
                belowLeft: true, title: name);
        }

        internal void EnterSelectMode()
        {
            _selectMode = true;
            _selected.Clear();
            _batchBar.Visibility = ViewStates.Visible;
            UpdateBatchBar();
        }

        internal void ExitSelectMode()
        {
            _selectMode = false;
            _selected.Clear();
            _batchBar.Visibility = ViewStates.Gone;
            _adapter.NotifyDataSetChanged();
        }

        internal void UpdateBatchBar()
        {
            _selCount!.Text = _selected.Count == 0 ? "勾选要删除的视频" : $"已选 {_selected.Count} 项";
            if (_selAllBtn != null)
                _selAllBtn.Text = (_filtered.Count > 0 && _selected.Count == _filtered.Count) ? "全不选" : "全选";
        }

        /// <summary>全选/全不选 (按当前过滤列表)</summary>
        private void BatchToggleAll()
        {
            if (_selected.Count == _filtered.Count && _filtered.Count > 0) _selected.Clear();
            else foreach (var v in _filtered) _selected.Add(v.Path);
            UpdateBatchBar();
            _adapter.NotifyDataSetChanged();
        }

        /// <summary>反选</summary>
        private void BatchInvert()
        {
            var flip = _filtered.Select(v => v.Path).Where(p => !_selected.Remove(p)).ToList();
            foreach (var p in flip) _selected.Add(p);
            UpdateBatchBar();
            _adapter.NotifyDataSetChanged();
        }

        private void DeleteSelected()
        {
            if (_selected.Count == 0) { ShowHomeHint("先勾选要删除的视频"); return; }
            var paths = _selected.ToList(); // 先拿到清单 (退出多选会清空选中, 顺序不能反)
            int n = paths.Count;
            var sum = DeleteGuard.Summarize(paths, SizeOf);
            var names = string.Join("、", sum.Samples) + (sum.Count > sum.Samples.Count ? $" 等 {sum.Count} 项" : "");
            TaoPopup.ShowMessage(this, "批量删除",
                $"共 {sum.Count} 项 · {DeleteGuard.FormatSize(sum.TotalBytes)}\n{names}\n\n点删除后会弹系统确认, 确认后删除; 相册回收站里可以找回。",
                new (string, Action?, bool)[]
                {
                    ("取消", null, false),
                    ("删除", () => { ExitSelectMode(); DeleteFiles(paths); }, true),
                });
        }

        // ================= 列表行 =================

        /// <summary>构造列表行内容: t=紧凑文字行, g=图文行; 第 0 个固定是勾选圈 (v3.3 行体卡片化)</summary>
        internal View BuildRowContent(string mode)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(TaoUi.Dp(this, 14), TaoUi.Dp(this, 12), TaoUi.Dp(this, 14), TaoUi.Dp(this, 12));
            row.Background = TaoUi.Card(this, 24);   // v3.5 ColorOS 卡片: 大圆角无描边, 靠投影分层
            row.Elevation = 4;

            var chk = new TextView(this) { TextSize = TaoUi.Sp(this, 20), Visibility = ViewStates.Gone };
            chk.SetTextColor(TaoTheme.Accent);
            chk.SetIncludeFontPadding(false);
            row.AddView(chk, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            { RightMargin = TaoUi.Dp(this, 10) });

            if (mode == "t")
            {
                var tcol = new LinearLayout(this) { Orientation = Orientation.Vertical };
                var tTitle = new TextView(this) { TextSize = TaoUi.Sp(this, 16) };
                tTitle.SetTextColor(TaoTheme.TextMain);
                var tSize = new TextView(this) { TextSize = TaoUi.Sp(this, 12) };
                tSize.SetTextColor(TaoTheme.TextSub);
                tcol.AddView(tTitle);
                tcol.AddView(tSize);
                tcol.AddView(TaoUi.MakeProgressTrack(this));
                row.AddView(tcol, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            }
            else
            {
                var thumb = new ImageView(this) { Background = new ColorDrawable(TaoTheme.TextSub) };   // v25 ④: 占位底加深 (Stroke 天青档太淡), 载图前清晰可辨
                // v23 (老板令「预览图对齐右侧显示最大高度」): 高度不再写死 64dp, 撑满行高 (行高由右侧文字块决定),
                // 最小 64dp 兜底防一行标题时缩成条;
                // v25 (老板令「预览图就是卡片, 卡片就是预览图」): 等比铺满整个框不露两条底色边——
                // 宽度按真实比例给够 (ApplyThumbAspect), 万一宽度被保底/封顶钳住就等比裁切铺满, 任何情况不露边。
                thumb.SetScaleType(ImageView.ScaleType.CenterCrop);
                // v3.5 ColorOS 圆角缩略图: 占位底与帧图都走同一圆角裁切
                var thumbBg = new GradientDrawable();
                thumbBg.SetColor(TaoTheme.TextSub);
                thumbBg.SetCornerRadius(TaoUi.Dp(this, 14));
                thumb.Background = thumbBg;
                thumb.OutlineProvider = ViewOutlineProvider.Background;
                thumb.ClipToOutline = true;
                var thumbLp = new LinearLayout.LayoutParams(TaoUi.Dp(this, 110), ViewGroup.LayoutParams.MatchParent) { RightMargin = TaoUi.Dp(this, 14) };
                thumbLp.Gravity = GravityFlags.CenterVertical;
                thumb.SetMinimumHeight(TaoUi.Dp(this, 64));
                row.AddView(thumb, thumbLp);
                var col = new LinearLayout(this) { Orientation = Orientation.Vertical };
                var t2 = new TextView(this) { TextSize = TaoUi.Sp(this, 16) };
                t2.SetTextColor(TaoTheme.TextMain);
                var size = new TextView(this) { TextSize = TaoUi.Sp(this, 12) };
                size.SetTextColor(TaoTheme.TextSub);
                col.AddView(t2);
                col.AddView(size);
                col.AddView(TaoUi.MakeProgressTrack(this));
                row.AddView(col, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            }
            return row;
        }

        // ================= 适配器与行容器 =================

        // v3.4 缩略图效率: 解码并发闸门 + 缓存出入队记录 (超上限最旧先出)
        private static readonly System.Threading.SemaphoreSlim _thumbGate = new(6);
        private const int ThumbCacheMax = 300;
        private readonly Queue<string> _thumbOrder = new();
        // v3.7: 解码失败负缓存 (本会话不再反复解, 滚动不被反复拖慢) + 快滑暂停旗标
        private readonly HashSet<string> _thumbFailed = new(StringComparer.OrdinalIgnoreCase);
        private static volatile bool _thumbPaused;

        /// <summary>图文列表适配器: 首帧缩略图 + 名称 + 大小</summary>
        internal class VideoAdapter : BaseAdapter<VideoItem>
        {
            private readonly MainActivity _act;
            public VideoAdapter(MainActivity act) { _act = act; }
            public override VideoItem this[int position] => _act._filtered[position];
            public override int Count => _act._filtered.Count;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var item = _act._filtered[position];
                var mode = _act._galleryMode ? "g" : "t";
                HomeRow wrap;
                View row;
                if (convertView is HomeRow hr && hr.ContentMode == mode)
                {
                    wrap = hr;
                    row = hr.Content;
                }
                else
                {
                    row = _act.BuildRowContent(mode);
                    HomeRow fresh = null!;
                    fresh = new HomeRow(_act,
                        onClick: () => _act.OnRowTap(fresh),
                        onLongPress: () => _act.OnRowLongPress(fresh));
                    wrap = fresh;
                    wrap.ContentMode = mode;
                    wrap.Attach(row);
                }

                if (mode == "t")
                {
                    var textRow = (LinearLayout)row;
                    var chk = (TextView)textRow.GetChildAt(0)!;
                    var tc = (LinearLayout)textRow.GetChildAt(1)!;
                    var tTitle = (TextView)tc.GetChildAt(0)!;
                    var tSize = (TextView)tc.GetChildAt(1)!;
                    tTitle.Text = item.Name;
                    tSize.Text = item.SizeText;
                    BindCheck(chk, item);
                    BindProgress(tc, item);
                }
                else
                {
                    var galleryRow = (LinearLayout)row;
                    var chk = (TextView)galleryRow.GetChildAt(0)!;
                    var thumb = (ImageView)galleryRow.GetChildAt(1)!;
                    var col = (LinearLayout)galleryRow.GetChildAt(2)!;
                    var title = (TextView)col.GetChildAt(0)!;
                    var size = (TextView)col.GetChildAt(1)!;
                    title.Text = item.Name;
                    size.Text = item.SizeText;
                    BindCheck(chk, item);
                    BindProgress(col, item);
                    thumb.Tag = item.Path;
                    lock (_act._thumbLock)
                    {
                        if (_act._thumbs.TryGetValue(item.Path, out var ready))
                        {
                            thumb.SetImageBitmap(ready);
                            _act.ApplyThumbAspect(thumb, ready);
                        }
                        else
                        {
                            thumb.SetImageBitmap(null);
                            _act.ApplyThumbAspect(thumb, null);
                            _act.LoadThumb(item.Path, thumb);
                        }
                    }
                }
                wrap.Tag = item.Path;
                return wrap;
            }

            private void BindCheck(TextView chk, VideoItem item)
            {
                chk.Visibility = _act._selectMode ? ViewStates.Visible : ViewStates.Gone;
                chk.Text = _act._selected.Contains(item.Path) ? "●" : "○";
            }

            private void BindProgress(LinearLayout col, VideoItem item)
            {
                var track = (LinearLayout?)col.GetChildAt(col.ChildCount - 1);
                if (track == null) return;
                var haveResume = AppSettings.Current.Resume.TryGetValue(item.Path, out var resumeMs);
                var haveDur = AppSettings.Current.Durations.TryGetValue(item.Path, out var durMs);
                if (haveResume && haveDur && durMs > 0 && resumeMs > 0 && resumeMs < durMs * 0.98)
                {
                    track.Visibility = ViewStates.Visible;
                    double frac = Math.Clamp((double)resumeMs / durMs, 0.0, 1.0);
                    var fill = (View)track.GetChildAt(0)!;
                    var lp = (LinearLayout.LayoutParams)fill.LayoutParameters!;
                    lp.Weight = (float)frac;
                    fill.LayoutParameters = lp;
                }
                else
                {
                    track.Visibility = ViewStates.Gone;
                }
            }
        }

        /// <summary>给可见行补图 (v3.13 重构): 解码统一走 DecodeThumb (内存→磁盘→取帧), 出图回贴; 行已滚走就不贴。</summary>
        internal async void LoadThumb(string path, ImageView thumb)
        {
            lock (_thumbLock)
            {
                if (_thumbs.TryGetValue(path, out var hit)) { thumb.SetImageBitmap(hit); return; }
                if (_thumbFailed.Contains(path)) return;          // 解不出的不再反复尝试
            }
            if (thumb.Tag?.ToString() != path) return;        // 行已被复用成别的视频, 不解码
            var bmp = await DecodeThumb(path);
            if (bmp == null) return;
            if (thumb.Tag?.ToString() != path) return;        // 解码期间行已滚走, 不回贴
            thumb.SetImageBitmap(bmp);
            ApplyThumbAspect(thumb, bmp);   // v24 ⑧: 图到了按真实比例校正宽度
        }

        // ================= v24 ⑧ 预览图等比填满行高、宽度自适应 =================

        /// <summary>v24 ⑧ (老板令「必须等比填满行高, 宽度不够可以调整」): 按缩略图真实比例算宽——
        /// 高度对齐行高, 宽=高×比例, 图正好填满整个框不露两条底色; 竖片太窄保底最小宽, 超宽封顶。
        /// fixedHeightDp>0 (抽屉小行 42dp) 直接算; 行高动态 (首页行) 量到实际高再算, 没图先按 16:9 占位。</summary>
        internal void ApplyThumbAspect(ImageView thumb, Bitmap? bmp, int fixedHeightDp = 0)
        {
            float aspect = bmp != null && bmp.Width > 0 && bmp.Height > 0 ? (float)bmp.Width / bmp.Height : 16f / 9f;
            if (fixedHeightDp > 0)
            {
                SetThumbWidth(thumb, (int)(TaoUi.Dp(this, fixedHeightDp) * aspect), TaoUi.Dp(this, 48), TaoUi.Dp(this, 96));
                return;
            }
            thumb.Post(() =>
            {
                int h = thumb.Height > 0 ? thumb.Height : TaoUi.Dp(this, 90);
                SetThumbWidth(thumb, (int)(h * aspect), TaoUi.Dp(this, 56), TaoUi.Dp(this, 160));
            });
        }

        private static void SetThumbWidth(ImageView thumb, int w, int min, int max)
        {
            if (thumb.LayoutParameters is LinearLayout.LayoutParams lp)
            {
                int cw = Math.Clamp(w, min, max);
                if (lp.Width != cw) { lp.Width = cw; thumb.LayoutParameters = lp; }
            }
        }

        // v3.13 预览图磁盘缓存: 解好的帧按路径哈希落 CacheDir, 重启/重扫后一进列表就有图, 不再每次重解
        private string? _thumbDir;
        private string ThumbDir => _thumbDir ??= System.IO.Path.Combine(CacheDir!.AbsolutePath, "thumbs");

        private static string ThumbKey(string path, long len)
        {
            using var md5 = System.Security.Cryptography.MD5.Create();
            return BitConverter.ToString(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(path + "|" + len))).Replace("-", "").ToLowerInvariant();
        }

        private static long ThumbLen(string path) { try { return new System.IO.FileInfo(path).Length; } catch { return 0; } }

        /// <summary>预览图解码全链 (v3.13): ①内存缓存 → ②磁盘缓存 → ③MediaMetadataRetriever 取帧;
        /// 并发闸门最多 3 路同时解码; 多时间点取帧失败记负缓存本会话不再重试; 内存封顶 300 条最旧先出。</summary>
        // v3.18 修「预览缓存没起作用」: 在途解码改共享任务——预热队列占住路径时, 可见行等同一结果
        // 而不是空手而回; 预热解完即时回贴, 不再整列灰着等滚动
        private readonly object _thumbInFlightLock = new();
        private readonly Dictionary<string, Task<Bitmap?>> _thumbInFlight = new();

        private Task<Bitmap?> DecodeThumb(string path)
        {
            lock (_thumbLock)
            {
                if (_thumbs.TryGetValue(path, out var hit)) return Task.FromResult<Bitmap?>(hit);
                if (_thumbFailed.Contains(path)) return Task.FromResult<Bitmap?>(null);
            }
            lock (_thumbInFlightLock)
            {
                if (_thumbInFlight.TryGetValue(path, out var inflight)) return inflight;
                var task = DecodeThumbCore(path);
                _thumbInFlight[path] = task;
                return task;
            }
        }

        private async Task<Bitmap?> DecodeThumbCore(string path)
        {
            try
            {
                await _thumbGate.WaitAsync();
                try
                {
                    lock (_thumbLock)
                    {
                        if (_thumbs.TryGetValue(path, out var again)) return again;   // 双检: 排队期间别处已解出
                    }
                    var disk = await System.Threading.Tasks.Task.Run(() => TryLoadThumbDisk(path));   // v3.16: 读盘+解码出主线程
                    if (disk != null) { CacheThumb(path, disk); return disk; }

                    var bmp = await System.Threading.Tasks.Task.Run(() =>
                    {
                        try
                        {
                            using var retr = new global::Android.Media.MediaMetadataRetriever();
                            retr.SetDataSource(path);
                            int targetW = TaoUi.Dp(this, 110), targetH = TaoUi.Dp(this, 64);
                            int vw = int.TryParse(retr.ExtractMetadata((int)global::Android.Media.MetadataKey.VideoWidth), out var w) ? w : 0;
                            int vh = int.TryParse(retr.ExtractMetadata((int)global::Android.Media.MetadataKey.VideoHeight), out var h) ? h : 0;
                            double cover = (vw > 0 && vh > 0) ? Math.Max((double)targetW / vw, (double)targetH / vh) : 1;
                            int wantW = vw > 0 ? Math.Max(1, (int)Math.Round(vw * cover)) : targetW;
                            int wantH = vh > 0 ? Math.Max(1, (int)Math.Round(vh * cover)) : targetH;

                            // 多时间点逐个试 (ClosestSync 最近帧, 寻址最快): 首帧是黑帧/损坏或取不出的,
                            // 1s 和片长 10% 处通常能出图
                            Bitmap? frame = null;
                            int durUs = 0;
                            if (int.TryParse(retr.ExtractMetadata((int)global::Android.Media.MetadataKey.Duration), out var durMs) && durMs > 0)
                                durUs = durMs * 1000;
                            // 黑屏免入 (2026-11-07 用户定): 逐时间点取帧, 平均亮度达标的才算"有画面";
                            // 片头黑帧直接跳过, 全部偏暗时用最亮的一帧兜底, 绝不交黑屏给预览
                            Bitmap? best = null; double bestY = -1;
                            foreach (var atUs in ThumbStamps(durUs))
                            {
                                Bitmap? f = null;
                                if (OperatingSystem.IsAndroidVersionAtLeast(27) && vw > 0 && vh > 0)
                                    f = retr.GetScaledFrameAtTime(atUs, global::Android.Media.Option.ClosestSync, wantW, wantH);
                                f ??= retr.GetFrameAtTime(atUs, global::Android.Media.Option.ClosestSync);
                                if (f == null) continue;
                                double y = ThumbMeanLuma(f);
                                if (y > bestY) { best?.Recycle(); best = f; bestY = y; }
                                else f.Recycle();
                                if (y >= ThumbLumaMin) break;
                            }
                            frame = best;
                            if (frame == null) return null;
                            // 兜底再等比收一刀: 只缩不放, 宽高比保持 (交给 CenterCrop 裁掉超出部分)
                            double fw = frame.Width, fh = frame.Height;
                            double fit = Math.Min(targetW / fw, targetH / fh);
                            if (fit < 1)
                            {
                                var scaled = Bitmap.CreateScaledBitmap(frame, Math.Max(1, (int)(fw * fit)), Math.Max(1, (int)(fh * fit)), true);
                                if (scaled != frame) frame.Recycle();
                                frame = scaled;
                            }
                            return frame;
                        }
                        catch { return null; }
                    });
                    if (bmp == null) { lock (_thumbLock) { _thumbFailed.Add(path); } return null; }   // 全时间点解不出: 记入负缓存, 不再重试
                    SaveThumbDisk(path, bmp);
                    CacheThumb(path, bmp);
                    return bmp;
                }
                finally { _thumbGate.Release(); }
            }
            finally
            {
                lock (_thumbInFlightLock) { _thumbInFlight.Remove(path); }
            }
        }

        private void CacheThumb(string path, Bitmap bmp)
        {
            lock (_thumbLock)
            {
                _thumbs[path] = bmp;
                _thumbOrder.Enqueue(path);
                while (_thumbOrder.Count > ThumbCacheMax)
                {
                    var oldest = _thumbOrder.Dequeue();
                    if (_thumbOrder.Contains(oldest)) continue;   // 同路径重复入队时, 留最新一份
                    _thumbs.Remove(oldest);   // 逐出交给 GC 回收, 不强行 Recycle (可能还被显示着)
                }
            }
        }

        private Bitmap? TryLoadThumbDisk(string path)
        {
            try
            {
                var f = System.IO.Path.Combine(ThumbDir, ThumbKey(path, ThumbLen(path)) + ".jpg");
                if (!System.IO.File.Exists(f)) return null;
                var bytes = System.IO.File.ReadAllBytes(f);
                return BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length);
            }
            catch { return null; }
        }

        private void SaveThumbDisk(string path, Bitmap bmp)
        {
            try
            {
                System.IO.Directory.CreateDirectory(ThumbDir);
                using var fs = System.IO.File.Create(System.IO.Path.Combine(ThumbDir, ThumbKey(path, ThumbLen(path)) + ".jpg"));
                bmp.Compress(Bitmap.CompressFormat.Jpeg!, 85, fs);
                PruneThumbDisk();
            }
            catch (Exception ex) { AppLog.W($"[safe] 缩略图落盘失败 {path}: {ex.Message}"); }
        }

        /// <summary>磁盘缓存封顶 600 张, 超了最旧先删。</summary>
        private void PruneThumbDisk()
        {
            try
            {
                var files = new System.IO.DirectoryInfo(ThumbDir).GetFiles("*.jpg");
                if (files.Length <= 600) return;
                foreach (var f in files.OrderBy(x => x.LastWriteTimeUtc).Take(files.Length - 600))
                { try { f.Delete(); } catch (Exception ex) { AppLog.W($"[safe] 缩略图清理失败 {f.Name}: {ex.Message}"); } }
            }
            catch (Exception ex) { AppLog.W($"[safe] 缩略图清理失败: {ex.Message}"); }
        }

        /// <summary>v3.13 预加载: 从 from 项起向后预解 count 张预览图, 用户一划到就有图。去重与限流都在 DecodeThumb 里。</summary>
        private void PreloadThumbs(int from, int count)
        {
            if (_thumbPaused) return;
            for (int i = Math.Max(0, from); i < _filtered.Count && i < from + count; i++)
            {
                var p = _filtered[i].Path;
                                _ = DecodeThumb(p);
            }
        }

        /// <summary>取帧时间点序列 (微秒): 1s → 片长10% → 3s → 0s, 逐个试到出图为止。</summary>
        /// <summary>预览图亮度门槛 (0-255): 低于此值视为黑帧/黑屏, 跳过不进预览</summary>
        internal const double ThumbLumaMin = 16.0;

        /// <summary>帧平均亮度 (Rec.601 加权, 0-255); 读不出像素当有画面处理, 不误杀</summary>
        internal static double ThumbMeanLuma(global::Android.Graphics.Bitmap b)
        {
            try
            {
                int w = b.Width, h = b.Height;
                var px = new int[w * h];
                b.GetPixels(px, 0, w, 0, 0, w, h);
                long sum = 0;
                for (int i = 0; i < px.Length; i++)
                {
                    int c = px[i];
                    sum += (((c >> 16) & 0xFF) * 299 + ((c >> 8) & 0xFF) * 587 + (c & 0xFF) * 114) / 1000;
                }
                return sum / (double)px.Length;
            }
            catch { return 255.0; }
        }

        private static System.Collections.Generic.IEnumerable<long> ThumbStamps(int durUs)
        {
            yield return 1_000_000L;
            if (durUs > 5_000_000) yield return (long)(durUs * 0.1);
            yield return 3_000_000L;
            yield return 0;
        }

        /// <summary>快滑停稳后把屏幕里还没有图的行补上 (列表滚停不会重走 GetView, 只能这里手动触发)。</summary>
        private void RefreshVisibleThumbs()
        {
            int first = _list.FirstVisiblePosition, last = _list.LastVisiblePosition;
            for (int i = first; i <= last; i++)
            {
                if (_list.GetChildAt(i - first) is not HomeRow hr) continue;
                if (hr.Content is not LinearLayout ll || ll.ChildCount < 3) continue;
                if (ll.GetChildAt(1) is not ImageView iv) continue;
                var p = iv.Tag?.ToString();
                bool cached;
                lock (_thumbLock) { cached = p != null && (_thumbs.ContainsKey(p) || _thumbFailed.Contains(p)); }
                if (p == null || cached) continue;
                LoadThumb(p, iv);
            }
            // v23: 抽屉列表可见行同步补图 (滚停不重走 GetView)
            if (_drawerList != null && _drawerShown)
            {
                int dFirst = _drawerList.FirstVisiblePosition, dLast = _drawerList.LastVisiblePosition;
                for (int i = dFirst; i <= dLast; i++)
                {
                    if (_drawerList.GetChildAt(i - dFirst) is not LinearLayout dr) continue;
                    if (dr.GetChildAt(0) is not ImageView div) continue;
                    var dp = div.Tag?.ToString();
                    bool dCached;
                    lock (_thumbLock) { dCached = dp != null && (_thumbs.ContainsKey(dp) || _thumbFailed.Contains(dp)); }
                    if (dp == null || dCached) continue;
                    LoadThumb(dp, div);
                }
            }
            PreloadThumbs(last + 1, 24);   // v3.13 停稳后顺带预解下一段, 一划到就有图
        }

        /// <summary>列表行容器: 包住内容并接管点按/长按; 复用时只换内容视图。</summary>
        internal class HomeRow : FrameLayout
        {
            public View Content = null!;
            public string? ContentMode;

            public HomeRow(global::Android.Content.Context ctx, Action onClick, Action onLongPress) : base(ctx)
            {
                Clickable = true;
                LongClickable = true;
                // 卡片行与搜索框左缘对齐 (v3.11: 左侧不再内缩 12dp); 右侧留白交给列表的滚动条槽
                SetPadding(0, TaoUi.Dp((Activity)ctx, 5), 0, 0);
                float slop = ViewConfiguration.Get(ctx)!.ScaledTouchSlop;
                float downX = 0, downY = 0;
                bool moved = false;
                Touch += (s, e) =>
                {
                    var ev = e.Event!;
                    switch (ev.ActionMasked)
                    {
                        case MotionEventActions.Down:
                            downX = ev.GetX(); downY = ev.GetY(); moved = false;
                            e.Handled = true;
                            break;
                        case MotionEventActions.Move:
                            if (Math.Abs(ev.GetX() - downX) > slop || Math.Abs(ev.GetY() - downY) > slop) moved = true;
                            e.Handled = true;
                            break;
                        case MotionEventActions.Up:
                            if (!moved) onClick();
                            e.Handled = true;
                            break;
                        case MotionEventActions.Cancel:
                            e.Handled = true;
                            break;
                    }
                };
                LongClick += (s, e) => { if (e.Handled) onLongPress(); };
            }

            public void Attach(View content)
            {
                Content = content;
                AddView(content, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            }
        }
    }
}
