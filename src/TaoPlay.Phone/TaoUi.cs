using System;
using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using TaoPlay.Phone.Model;

namespace TaoPlay.Phone
{
    /// <summary>
    /// Tao 界面工厂 (v3.0 重做版): 主页/播放页/下载面板所有控件统一从这里出。
    /// 颜色一律取自 TaoTheme ( TaoPalette 唯一事实源), 界面层不许出现写死的色值;
    /// 按钮=纯图标加大、整格命中; 输入框=圆角卡片; 提示=说人话。
    /// </summary>
    internal static class TaoUi
    {
        /// <summary>v20 第9项 (老板令「所有页面元素不许写死」): 界面元素按屏幕短边等比换算——
        /// 短边像素对 390 基准 (TaoLive UiScale vc117 口径简化版, 纯分辨率比例, 不分文字/间距两套)。
        /// ScreenScale=短边px/(390×首启密度); 横竖屏同短边 → 元素尺寸一致, 横屏不按宽缩放爆炸。
        /// OnCreate 界面构建前装载。</summary>
        public static float ScreenScale = 1f;

        /// <summary>v20: 装载等比缩放基准 (OnCreate 界面构建前调用)。首启密度未拍板时落当前密度并存档。</summary>
        public static void EnsureScale(Activity act)
        {
            var dm = act.Resources!.DisplayMetrics!;
            float shortEdge = Math.Min(dm.WidthPixels, dm.HeightPixels);
            float densityRef = Model.AppSettings.Current.DensityRef;
            if (densityRef <= 0)
            {
                densityRef = dm.Density;
                Model.AppSettings.Current.DensityRef = densityRef;
                try { Dal.SettingsFile.Save(Model.AppSettings.Current); }
                catch (Exception ex) { AppLog.W($"[safe] 首启密度存档失败: {ex.Message}"); }
            }
            ScreenScale = shortEdge / (390f * densityRef);
            if (ScreenScale <= 0f || float.IsNaN(ScreenScale)) ScreenScale = 1f;
        }

        /// <summary>dp -> px (v20 起乘屏幕短边等比系数, 全元素随屏走不写死)</summary>
        public static int Dp(Activity act, float dp) => (int)(dp * act.Resources!.DisplayMetrics!.Density * ScreenScale + 0.5f);

        /// <summary>v20: 字号随屏幕短边等比 (入参 dp 字号出缩放后 dp 值, 渲染层自乘密度; 调用点零改动语义不变)</summary>
        public static float Sp(Activity act, float v) => v * ScreenScale;

        public static float Density(Activity act) => act.Resources!.DisplayMetrics!.Density;

        /// <summary>圆角面板底 (控件面, 无描边), 输入框/卡片统一外观。
        /// v3.5 对齐 ColorOS: 分层靠大圆角 + 柔和投影, 不再画细描边 (道系色板不变)。
        /// v20 水玻璃陶瓷: 控件面改半透明瓷釉 (内容层标准材质, 透而不虚, 陶瓷层次保留)。</summary>
        public static GradientDrawable Card(Activity act, float cornerDp = 24, float strokeDp = 0)
        {
            var gd = new GradientDrawable();
            var f = TaoTheme.Face;
            gd.SetColor(Color.Argb(232, f.R, f.G, f.B));   // 瓷釉面微透, 底色隐约可透
            if (strokeDp > 0) gd.SetStroke(Math.Max(1, (int)Math.Ceiling(strokeDp * Density(act))), TaoTheme.Stroke);
            gd.SetCornerRadius(cornerDp * Density(act));
            return gd;
        }

        /// <summary>v20 水玻璃陶瓷浮层卡 (苹果 Liquid Glass 常规款 × 陶系瓷釉):
        /// 高透深玻璃底 + 细白描边高光 + 顶部一道高光渐变 (玻璃上缘折光) + 柔和投影。
        /// 弹层/菜单统一出口, 一处全覆盖。</summary>
        public static Drawable DarkGlassCard(Activity act, float cornerDp)
        {
            float r = cornerDp * Density(act);
            var baseGd = new GradientDrawable();
            baseGd.SetCornerRadius(r);
            baseGd.SetColor(FunctionalColors.DarkGlassFill());
            baseGd.SetStroke(Math.Max(1, (int)Math.Ceiling(Density(act))), FunctionalColors.DarkGlassStroke());

            var sheen = new GradientDrawable();
            sheen.SetCornerRadius(r);
            sheen.SetColors(new[] { FunctionalColors.GlassSheen().ToArgb(), Color.Transparent.ToArgb() });
            sheen.SetOrientation(GradientDrawable.Orientation.TopBottom);

            return new LayerDrawable(new Drawable[] { baseGd, sheen });
        }

        /// <summary>Tao 图标: 全部自绘单色矢量 (TaoIcon.IconView, 与 TaoZip 手机版同一体系),
        /// 不依赖手机字库也不依赖资源文件, 任何机型不会出现方框;
        /// 统一主题色着色; 尺寸居中不放大, 符合「不用大, 要合适」。</summary>
        public static IconView MakeIcon(Activity act, IconKind kind, float sizeDp, Color? color = null)
        {
            var iv = new IconView(act);
            iv.Bind(kind, color ?? TaoTheme.TextMain);
            // v3.11 关键修复: 图标自身绝不可点 —— 玻璃圆钮里图标一旦可点, 点图标那一下被它吃掉,
            // 外层按钮的 Click 收不到, 表现就是「只有中间图标按着灵, 整块按不动」。
            // 挂了 Click 的视图框架会自动恢复可点, 这里只管当纯图案用。
            iv.Clickable = false;
            iv.Focusable = false;
            iv.FocusableInTouchMode = false;
            return iv;
        }

        /// <summary>换图标并保持主题色着色 (播放/暂停、全屏进出这类状态切换用)。</summary>
        public static void SetIcon(IconView iv, IconKind kind, Color? color = null)
            => iv.Bind(kind, color ?? TaoTheme.TextMain);

        /// <summary>换玻璃圆钮里的图标 (播放/暂停、全屏进出这类状态切换用)。</summary>
        public static void SetGlassIcon(FrameLayout btn, IconKind kind, Color? color = null)
        {
            if (btn.GetChildAt(0) is IconView iv) iv.Bind(kind, color ?? FunctionalColors.OnGlass());
        }

        /// <summary>描边胶囊按钮 (图标 + 文字), 主页动作条用; v3.5 全圆角胶囊对齐 ColorOS。</summary>
        public static LinearLayout MakePill(Activity act, IconKind kind, string label, Action click)
        {
            float d = Density(act);
            var pill = new LinearLayout(act) { Orientation = Orientation.Horizontal };
            pill.SetGravity(GravityFlags.Center);
            pill.Clickable = true;
            pill.Background = Card(act, 24);

            var ic = MakeIcon(act, kind, 16, TaoTheme.Accent);
            var lb = new TextView(act) { Text = label, TextSize = Sp(act, 14) };
            lb.SetIncludeFontPadding(false);
            lb.SetTextColor(TaoTheme.TextMain);
            pill.AddView(ic, new LinearLayout.LayoutParams(Dp(act, 18), Dp(act, 18)));
            pill.AddView(lb, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            ((LinearLayout.LayoutParams)lb.LayoutParameters!).LeftMargin = Dp(act, 7);
            pill.Click += (s, e) => click();
            return pill;
        }

        /// <summary>圆角卡片输入框 (去系统下划线)</summary>
        public static EditText MakeInput(Activity act, string hint)
        {
            var et = new EditText(act) { Hint = hint, TextSize = Sp(act, 15) };
            et.SetSingleLine(true);
            et.SetTextColor(TaoTheme.TextMain);
            et.SetHintTextColor(TaoTheme.TextSub);
            et.Background = Card(act, 22);
            et.SetPadding(Dp(act, 16), Dp(act, 13), Dp(act, 16), Dp(act, 13));
            return et;
        }

        /// <summary>玻璃质感小圆钮 (播放页控制行): 半透明玻璃底 + 居中小图标, 图标显式尺寸不撑满。</summary>
        public static FrameLayout MakeGlassBtn(Activity act, IconKind kind, float iconDp, Action click, bool darkGlass = false)
        {
            var btn = new FrameLayout(act);
            // v20 水玻璃圆钮: 半透明玻璃底 + 边缘高光描边 + 顶部高光渐变 (Liquid Glass 折光) + 陶瓷柔和投影
            // v24 ⑥ (老板令「播放暂停/解锁键最高对比度」): darkGlass=true 走主题调深玻璃底+深描边, 图标恒白
            // v25 (老板令「所有按钮配套主题清晰可见」): darkGlass 主钮改主题强调色块+同色深化描边, 图标恒白跳出
            var gd = new GradientDrawable();
            gd.SetShape(ShapeType.Oval);
            gd.SetColor(darkGlass ? FunctionalColors.AccentFill() : FunctionalColors.GlassFill());
            gd.SetStroke((int)Math.Ceiling(1 * Density(act)), darkGlass ? FunctionalColors.AccentStroke() : FunctionalColors.GlassStroke());
            var sheen = new GradientDrawable();
            sheen.SetShape(ShapeType.Oval);
            sheen.SetColors(new[] { FunctionalColors.GlassSheen().ToArgb(), Color.Transparent.ToArgb() });
            sheen.SetOrientation(GradientDrawable.Orientation.TopBottom);
            btn.Background = new LayerDrawable(new Drawable[] { gd, sheen });
            btn.Elevation = Dp(act, 2);
            btn.Clickable = true;

            // v25 (老板令「浅色配深色、深色配浅色」): 图标跟玻璃底深浅黑白自适应——浅玻璃深图标、深玻璃白图标;
            // darkGlass 强调主钮图标恒白 (强调色块上白图标三主题统一清晰)
            var iv = MakeIcon(act, kind, iconDp, darkGlass ? Color.White : FunctionalColors.OnGlass());
            var lp = new FrameLayout.LayoutParams(Dp(act, iconDp), Dp(act, iconDp));
            lp.Gravity = GravityFlags.Center;
            btn.AddView(iv, lp);
            btn.Click += (s, e) => click();
            return btn;
        }

        /// <summary>列表行内的观看进度细条: 轨道 + 点缀色填充; v3.5 圆头细条对齐 ColorOS。</summary>
        public static LinearLayout MakeProgressTrack(Activity act)
        {
            var track = new LinearLayout(act) { Orientation = Orientation.Horizontal, Visibility = ViewStates.Gone };
            var trackBg = new GradientDrawable();
            trackBg.SetColor(TaoTheme.Stroke);
            trackBg.SetCornerRadius(Dp(act, 2));   // 圆头轨道, 填充随裁切一起圆
            track.Background = trackBg;
            track.OutlineProvider = ViewOutlineProvider.Background;
            track.ClipToOutline = true;
            var fill = new View(act) { Background = new ColorDrawable(TaoTheme.Accent) };
            var rest = new View(act);
            track.AddView(fill, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent) { Width = 0, Weight = 0 });
            track.AddView(rest, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent) { Width = 0, Weight = 1 });
            return track;
        }

        /// <summary>系统状态栏高度 (px); 取不到给 24dp 兜底</summary>
        public static int StatusBarHeight(Activity act)
        {
            var res = act.Resources!;
            int sid = res.GetIdentifier("status_bar_height", "dimen", "android");
            return sid > 0 ? res.GetDimensionPixelSize(sid) : Dp(act, 24);
        }

        /// <summary>系统导航栏高度 (px); 取不到给 12dp 兜底</summary>
        public static int NavBarHeight(Activity act)
        {
            var res = act.Resources!;
            int bid = res.GetIdentifier("navigation_bar_height", "dimen", "android");
            return bid > 0 ? res.GetDimensionPixelSize(bid) : Dp(act, 12);
        }

        /// <summary>轻提示: 短时自动消失的浮层文字</summary>
        public static void Toast(Activity act, string msg, bool long_ = false)
        {
            global::Android.Widget.Toast.MakeText(act, msg, long_ ? ToastLength.Long : ToastLength.Short)!.Show();
        }
    }
}
