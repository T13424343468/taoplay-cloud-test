using System;

namespace TaoPlay.Phone.Model
{
    /// <summary>
    /// Tao 系三象主题色板 (纯数据, 各端自行映射为平台颜色):
    /// 0=水墨(默认, 宣纸白) / 1=天青(天青瓷) / 2=墨夜(深邃冷黑)。
    /// 编号语义全系统一; 数值母本 TaoZip v59 亮度阶梯 (水墨>天青>墨夜),
    /// 旧"浅色/深色"命名与实现退役。八键为四支柱(底/主字/点缀/标题栏)+控件面/描边/次要字/标题栏字。
    /// </summary>
    public class TaoPalette
    {
        public int Id;                      // 0水墨 1天青 2墨夜
        public string Name = "";            // 水墨/天青/墨夜
        public int Bg;                      // 页面底
        public int Face;                    // 控件面(卡片/输入框)
        public int Stroke;                  // 描边/分隔线
        public int TextMain;                // 主字
        public int TextSub;                 // 次要字
        public int Accent;                  // 点缀(进度条/选中态/强调)
        public int BarBg;                   // 标题栏底
        public int BarText;                 // 标题栏字

        public static readonly TaoPalette[] All =
        {
            new TaoPalette
            {
                Id = 0, Name = "水墨",
                Bg      = unchecked((int)0xFFF5F6F7),   // 宣纸白 (冷调中性, 不带暖黄; 老板 2026-12-06 令「要宣纸白 不要暖」)
                Face    = unchecked((int)0xFFFFFFFF),   // 控件面亮于底
                Stroke  = unchecked((int)0xFFA69C86),   // 描边: 暖灰褐
                TextMain= unchecked((int)0xFF2E2A22),   // 深墨主字
                TextSub = unchecked((int)0xFF6E6759),   // 次要字
                Accent  = unchecked((int)0xFF52708A),   // 青灰蓝点缀 (母本)
                BarBg   = unchecked((int)0xFFF5F6F7),
                BarText = unchecked((int)0xFF2E2A22),
            },
            new TaoPalette
            {
                Id = 1, Name = "天青",
                // v23 (老板 2026-12-06 令「天青太深, 越浅越好, 深色作强调色」): 主底提为极浅天青白,
                // 原中调釉色退役, 深黛青只作强调 (按钮/选中/进度), 文字深墨青保对比。
                // v24 (老板 2026-12-06 令「天青色还要再浅」): 底/面/描边整体再提一档, 近白淡青, 文字对比不动。
                Bg      = unchecked((int)0xFFF4F8F8),   // 近白淡青 (再提一档)
                Face    = unchecked((int)0xFFFBFDFD),   // 控件面近纯白
                Stroke  = unchecked((int)0xFFC2D6D7),   // 描边: 更淡青灰
                TextMain= unchecked((int)0xFF1C2E2E),   // 深墨青 (不变, 保对比)
                TextSub = unchecked((int)0xFF4A6468),   // 深青次字
                Accent  = unchecked((int)0xFF2C5F6E),   // 深黛青强调 (原主色转强调色)
                BarBg   = unchecked((int)0xFFF4F8F8),
                BarText = unchecked((int)0xFF1C2E2E),
            },
            new TaoPalette
            {
                Id = 2, Name = "墨夜",
                Bg      = unchecked((int)0xFF05070A),   // 深邃冷黑 (近纯黑带一丝蓝底, 深不见底; 老板 2026-12-06 令)
                Face    = unchecked((int)0xFF12161B),   // 控件面 (冷炭, 亮于底一档)
                Stroke  = unchecked((int)0xFF4A545E),   // 描边: 冷灰
                TextMain= unchecked((int)0xFFE8E3D5),   // 宣纸白 (母本)
                TextSub = unchecked((int)0xFFABA595),   // 次要字 (母本)
                Accent  = unchecked((int)0xFF6FA3BC),   // 黛青 (母本)
                BarBg   = unchecked((int)0xFF12161B),
                BarText = unchecked((int)0xFFE8E3D5),
            },
        };

        /// <summary>主题编号是否合法 (0=水墨 1=天青 2=墨夜)</summary>
        public static bool IsValidId(int id) => id >= 0 && id < All.Length;

        /// <summary>按编号取色板; 越界回落水墨 (预防性编码, 不抛异常)</summary>
        public static TaoPalette Get(int id) => IsValidId(id) ? All[id] : All[0];
    }
}
