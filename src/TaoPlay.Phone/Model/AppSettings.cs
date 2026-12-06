using System;
using System.Collections.Generic;

namespace TaoPlay.Phone.Model
{
    /// <summary>
    /// 应用设置实体 (三端共用): 主题 / 保存位置 / 扫描目录 / 续播记录。
    /// 纯数据对象; 文件读写由 TaoPlay.Phone.Dal.SettingsFile 负责。
    /// 各端启动时先设置 BaseDir (Windows: %APPDATA%, Android: 应用私有目录),
    /// 再由 DAL 加载后赋给 Current。
    /// </summary>
    public class AppSettings
    {
        /// <summary>主题: FollowSystem / Light / Dark (旧三值, 桌面版沿用; 手机版已改用 TaoThemeId)</summary>
        public string ThemeMode { get; set; } = "FollowSystem";

        /// <summary>Tao 系三象主题编号 (全系统一): 0=水墨(默认) 1=天青 2=墨夜。
        /// 旧"浅色/深色"命名与实现退役; 越界按水墨处理。</summary>
        public int TaoThemeId { get; set; } = 0;

        /// <summary>v25.1 (老板令「主题跟随系统自动设置」): 开=系统深浅色变化自动切主题
        /// (系统浅色→水墨, 系统深色→墨夜); 手动换主题即自动关, 想再跟系统从菜单开回来。</summary>
        public bool ThemeFollowSystem { get; set; } = true;

        /// <summary>截图保存位置 (桌面版)</summary>
        public string SnapshotFolder { get; set; } = "";

        /// <summary>主页自动扫描的目录 (由各端注入平台默认值)</summary>
        public List<string> ScanFolders { get; set; } = new List<string>();

        /// <summary>手动从主页移除的文件 (重扫后仍不出现)</summary>
        public HashSet<string> Excluded { get; set; } = new HashSet<string>();

        /// <summary>记忆播放倍速 (重启后沿用上次选择)</summary>
        public double PlaybackRate { get; set; } = 1.0;

        /// <summary>断点续播: 文件路径 -> 毫秒</summary>
        public Dictionary<string, double> Resume { get; set; } = new Dictionary<string, double>();

        /// <summary>已知的视频总时长 (毫秒), 供列表上画观看进度条</summary>
        public Dictionary<string, long> Durations { get; set; } = new Dictionary<string, long>();

        /// <summary>最近播放: 文件路径 -> 最后播放时刻 (Unix 毫秒), 供"最近播放优先"排序</summary>
        public Dictionary<string, long> Recent { get; set; } = new Dictionary<string, long>();

        /// <summary>媒体库排序: 最近播放优先</summary>
        public bool RecentFirst { get; set; } = false;

        /// <summary>列表排列模式 (v3.18.2 落盘): true=图文(带缩略图), false=紧凑(纯文字行); 重启后保持</summary>
        public bool GalleryMode { get; set; } = true;

        /// <summary>播放页自动旋转 (v3.12): 开 = 陀螺仪接管旋转方向, 全屏钮收起;
        /// 关 = 进播放页竖屏持稳, 用全屏钮手动切横屏/还原, 陀螺仪不再打扰</summary>
        public bool AutoRotate { get; set; } = true;

        /// <summary>v20 第9项: 首启密度基准 (界面等比缩放用)。首启拍板存档, 此后系统显示大小
        /// 怎么改都以它为「中」; 0=未拍板 (首启时落当前密度)。</summary>
        public float DensityRef { get; set; } = 0f;

        /// <summary>TaoAura 画质引擎开关 (2026-12-06 引擎接入令, 契约「开关可加可不加」, 老板倾向加、默认关):
        /// 开=解码器配引擎中间面, 帧经引擎加工后出画面; 关=解码直出视图面 (与 v25.3 行为逐位一致)。
        /// 挂点随会话开站创建, 切开关后下一次起播生效。</summary>
        public bool AuraEnabled { get; set; } = false;

        /// <summary>设置文件所在目录 (各端启动时注入, DAL 读写用)</summary>
        public static string BaseDir { get; set; } = "";

        /// <summary>内存中的当前设置单例</summary>
        public static AppSettings Current { get; set; } = new AppSettings();
    }
}
