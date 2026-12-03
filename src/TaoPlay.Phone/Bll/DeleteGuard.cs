using System;
using System.Collections.Generic;
using System.IO;

namespace TaoPlay.Phone.Bll
{
    /// <summary>
    /// 批量删除的保护逻辑 (纯逻辑, 三端共用, 可单测):
    /// 1) Summarize: 删除前统计条数/总大小/样例文件名, 供确认弹窗展示;
    /// 2) PlanTrash: 可撤销删除方案 —— 文件改移到回收站目录 (同盘改名, 瞬时完成),
    ///    目标重名自动加 _2/_3 后缀, 是否存在由占用回调判定;
    /// 3) PlanUndo: 撤销方案 —— 只还原原位仍为空的文件, 绝不覆盖原位新文件;
    /// 4) FormatSize: 人类可读大小。
    /// </summary>
    public static class DeleteGuard
    {
        public sealed class Summary
        {
            public int Count;
            public long TotalBytes;
            public readonly List<string> Samples = new List<string>(); // 最多3个文件名
        }

        public static Summary Summarize(IEnumerable<string>? paths, Func<string, long> sizeOf)
        {
            var r = new Summary();
            if (paths == null || sizeOf == null) return r;
            foreach (var p in paths)
            {
                if (string.IsNullOrEmpty(p)) continue;
                r.Count++;
                var len = sizeOf(p);
                if (len > 0) r.TotalBytes += len;
                if (r.Samples.Count < 3) r.Samples.Add(Path.GetFileName(p));
            }
            return r;
        }

        public sealed class Move
        {
            public string Src = "";
            public string Dst = "";
        }

        /// <summary>制定回收站改名方案; 不存在的文件不进方案</summary>
        public static List<Move> PlanTrash(IEnumerable<string>? paths, string trashDir,
            Func<string, bool>? exists)
        {
            var moves = new List<Move>();
            if (paths == null || string.IsNullOrEmpty(trashDir)) return moves;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in paths)
            {
                if (string.IsNullOrEmpty(p) || (exists != null && !exists(p))) continue;
                var stem = Path.GetFileNameWithoutExtension(p);
                var ext = Path.GetExtension(p);
                string dst;
                int i = 1;
                do { dst = Path.Combine(trashDir, stem + (i == 1 ? "" : "_" + i) + ext); i++; }
                while (used.Contains(dst) || (exists != null && exists(dst)));
                used.Add(dst);
                moves.Add(new Move { Src = p, Dst = dst });
            }
            return moves;
        }

        /// <summary>撤销方案: 原位已被新文件占用的不还原</summary>
        public static List<Move> PlanUndo(IEnumerable<Move>? moves, Func<string, bool>? exists)
        {
            var plan = new List<Move>();
            if (moves == null) return plan;
            foreach (var m in moves)
            {
                if (m == null || string.IsNullOrEmpty(m.Src) || string.IsNullOrEmpty(m.Dst)) continue;
                if (exists != null && exists(m.Src)) continue;
                plan.Add(m);
            }
            return plan;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / 1073741824.0).ToString("F2") + " GB";
            if (bytes >= 1L << 20) return (bytes / 1048576.0).ToString("F1") + " MB";
            if (bytes >= 1024) return (bytes / 1024.0).ToString("F0") + " KB";
            return bytes + " B";
        }
    }
}
