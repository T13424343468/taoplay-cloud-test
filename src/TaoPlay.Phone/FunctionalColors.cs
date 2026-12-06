using System;
using Android.Graphics;

namespace TaoPlay.Phone
{
    /// <summary>
    /// 功能色唯一出处: 危险(删除)/成功(完成)这类带语义的操作色。
    /// 主题色板 (TaoPalette) 之外唯一允许写字面色值的地方, 按三象各配一档保证可辨。
    /// </summary>
    public static class FunctionalColors
    {
        public static Color Danger()
        {
            // 墨夜下纯红偏暗看不清, 提亮度; 浅色主题用深红
            return TaoTheme.Cur.Id == 2 ? Color.ParseColor("#FF7B72") : Color.ParseColor("#C0392B");
        }

        public static Color Ok()
        {
            return TaoTheme.Cur.Id == 2 ? Color.ParseColor("#7BC47F") : Color.ParseColor("#2E7D32");
        }

        // ---- v20 水玻璃陶瓷材质 (苹果 Liquid Glass × 陶系瓷釉) ----
        // v23 (老板 2026-12-06 令「三主题各配玻璃, 玻璃跟主题、字跟玻璃」):
        // 玻璃底/描边按主题取色——浅象浅玻璃配深字, 墨夜深玻璃配白字; 高光渐变三象通用白。
        // 水玻璃口径: 内部更透、边缘高光更亮 (Liquid Glass「内部透明、边缘出高光」特征)。
        /// <summary>玻璃底 (播放页圆钮与浮层统一跟主题)。</summary>
        public static Color GlassFill() => TaoTheme.Cur.Id switch
        {
            0 => Color.Argb(165, 255, 255, 255),   // 水墨: 宣纸白玻璃
            1 => Color.Argb(160, 240, 248, 248),   // 天青: 浅青白玻璃
            _ => Color.Argb(150, 0, 0, 0),         // 墨夜: 深黑玻璃 (原深玻璃档)
        };
        /// <summary>玻璃边缘高光描边 (跟主题)。
        /// v25 (老板令「描边也浅色配深色、深色配浅色」): 水墨白高光在浅底上隐形, 改淡墨描边; 天青淡青在近白底上仍偏淡, 加深一档为深青灰; 墨夜细白原档可见保留。</summary>
        public static Color GlassStroke() => TaoTheme.Cur.Id switch
        {
            0 => Color.Argb(120, 30, 34, 36),      // 水墨: 淡墨描边 (原白高光浅底隐形)
            1 => Color.Argb(120, 120, 150, 152),   // 天青: 深青灰描边 (原淡青近白底不可见, 加深一档)
            _ => Color.Argb(90, 255, 255, 255),    // 墨夜: 细白描边 (原档)
        };
        /// <summary>玻璃上的图标/文字 (跟玻璃深浅黑白自适应, 不跟主题)。</summary>
        public static Color OnGlass() => TaoTheme.Cur.Id == 2
            ? Color.Argb(235, 255, 255, 255)       // 墨夜深玻璃: 白字
            : Color.Argb(235, 30, 34, 36);         // 浅玻璃: 墨字 (水墨/天青通用)

        /// <summary>玻璃上的次级文字 (v25 老板令「浅色配深色、深色配浅色」): 标题/取消这类弱一级, 70% 档。</summary>
        public static Color OnGlassSub() => TaoTheme.Cur.Id == 2
            ? Color.Argb(178, 255, 255, 255)       // 墨夜: 白 70%
            : Color.Argb(178, 30, 34, 36);         // 浅玻璃: 墨 70%

        /// <summary>水玻璃顶部高光渐变 (玻璃上缘折光, 自上而下淡出; 三象通用)。</summary>
        public static Color GlassSheen() => Color.Argb(52, 255, 255, 255);
        /// <summary>玻璃浮层底 (弹层/菜单/抽屉统一出口, v23 起跟主题)。</summary>
        public static Color DarkGlassFill() => TaoTheme.Cur.Id switch
        {
            0 => Color.Argb(170, 255, 255, 255),   // 水墨: 宣纸白玻璃浮层
            1 => Color.Argb(170, 240, 248, 248),   // 天青: 浅青白玻璃浮层
            _ => Color.Argb(150, 0, 0, 0),         // 墨夜: 深黑玻璃 (原档)
        };
        /// <summary>玻璃浮层描边 (跟主题)。</summary>
        public static Color DarkGlassStroke() => TaoTheme.Cur.Id switch
        {
            0 => Color.Argb(110, 166, 156, 134),   // 水墨: 淡墨描边
            1 => Color.Argb(110, 169, 194, 196),   // 天青: 淡青描边
            _ => Color.Argb(90, 255, 255, 255),    // 墨夜: 细白描边 (原档)
        };

        /// <summary>v25 (老板令「所有按钮配套主题清晰可见」): darkGlass 主钮底=主题强调色块, 三主题统一, 白图标跳出。</summary>
        public static Color AccentFill() => TaoTheme.Accent;

        /// <summary>v25: 强调主钮描边=强调色同系深化一档, 边界在强调色底上仍可辨。</summary>
        public static Color AccentStroke() => TaoTheme.Cur.Id switch
        {
            0 => Color.Argb(255, 58, 82, 102),     // 水墨: 青灰蓝深化
            1 => Color.Argb(255, 30, 68, 80),      // 天青: 深黛青深化
            _ => Color.Argb(255, 74, 118, 138),    // 墨夜: 黛青深化
        };
    }
}
