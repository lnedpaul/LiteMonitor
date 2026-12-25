using System;
using System.Collections.Generic;

namespace LiteMonitor.src.UI.Helpers
{
    /// <summary>
    /// 任务栏窗口可见性判定结果。
    /// </summary>
    public readonly struct TaskbarVisibilityVerdict
    {
        /// <summary>窗口自绘内容中不属于透明色键的像素数量（文字/图形）。</summary>
        public int InkPixels { get; }

        /// <summary>其中在屏幕抓图上与自绘像素一致的数量。</summary>
        public int MatchedPixels { get; }

        /// <summary>窗口是否确实画了可见内容（内容为空时不参与健康判定）。</summary>
        public bool HasContent { get; }

        /// <summary>屏幕上的像素是否与窗口自绘内容吻合（即窗口是否真的显示在屏幕上）。</summary>
        public bool LooksDisplayed { get; }

        public TaskbarVisibilityVerdict(int inkPixels, int matchedPixels, int minInkPixels, int matchPercentThreshold)
        {
            InkPixels = inkPixels;
            MatchedPixels = matchedPixels;
            HasContent = inkPixels >= minInkPixels;
            LooksDisplayed = !HasContent || (long)matchedPixels * 100 >= (long)inkPixels * matchPercentThreshold;
        }
    }

    /// <summary>
    /// 只做像素比较的纯逻辑，便于回归测试。
    /// 背景：Win11 任务栏由 XAML 合成层绘制，WS_CHILD 子窗口可能处于
    /// “IsWindowVisible=true、可命中、WM_PAINT 正常，但屏幕上不可见”的陈旧状态。
    /// 通过对比窗口自身 DC 与屏幕抓图即可识别该状态并触发重建。
    /// </summary>
    public static class TaskbarVisibilityProbe
    {
        public const int MinInkPixels = 12;
        public const int MatchPercentThreshold = 40;
        public const int KeyTolerance = 4;
        public const int MatchTolerance = 28;

        /// <summary>
        /// 比较两个 32bpp BGRA 顶向下像素缓冲区（长度均需 ≥ width*height*4）。
        /// </summary>
        public static TaskbarVisibilityVerdict Compare(
            byte[] ownBgra,
            byte[] screenBgra,
            int width,
            int height,
            byte keyR,
            byte keyG,
            byte keyB,
            int keyTolerance = KeyTolerance,
            int matchTolerance = MatchTolerance,
            int minInkPixels = MinInkPixels,
            int matchPercentThreshold = MatchPercentThreshold)
        {
            if (ownBgra == null) throw new ArgumentNullException(nameof(ownBgra));
            if (screenBgra == null) throw new ArgumentNullException(nameof(screenBgra));
            if (width < 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height < 0) throw new ArgumentOutOfRangeException(nameof(height));

            long totalBytes = (long)width * height * 4;
            if (ownBgra.Length < totalBytes) throw new ArgumentException("own buffer too small", nameof(ownBgra));
            if (screenBgra.Length < totalBytes) throw new ArgumentException("screen buffer too small", nameof(screenBgra));

            int ink = 0;
            int matched = 0;
            int totalPixels = width * height;

            for (int p = 0, i = 0; p < totalPixels; p++, i += 4)
            {
                byte b = ownBgra[i];
                byte g = ownBgra[i + 1];
                byte r = ownBgra[i + 2];

                // 透明色键像素不参与比较（屏幕上应当透出任务栏背景）。
                if (Math.Abs(r - (int)keyR) <= keyTolerance &&
                    Math.Abs(g - (int)keyG) <= keyTolerance &&
                    Math.Abs(b - (int)keyB) <= keyTolerance)
                {
                    continue;
                }

                ink++;

                if (Math.Abs((int)screenBgra[i] - b) <= matchTolerance &&
                    Math.Abs((int)screenBgra[i + 1] - g) <= matchTolerance &&
                    Math.Abs((int)screenBgra[i + 2] - r) <= matchTolerance)
                {
                    matched++;
                }
            }

            return new TaskbarVisibilityVerdict(ink, matched, minInkPixels, matchPercentThreshold);
        }
    }

    /// <summary>
    /// 连续多次检测不到自绘内容时才请求自愈，并限制重建频率，避免闪烁/死循环。
    /// </summary>
    public sealed class TaskbarVisibilityWatchdog
    {
        private readonly int _missesToRecover;
        private readonly long _recoverCooldownMs;
        private readonly int _maxRecoveriesPerWindow;
        private readonly long _windowMs;
        private readonly List<long> _recoveryTimes = new();
        private int _consecutiveMisses;

        public int ConsecutiveMisses => _consecutiveMisses;

        public TaskbarVisibilityWatchdog(
            int missesToRecover = 2,
            long recoverCooldownMs = 8000,
            int maxRecoveriesPerWindow = 3,
            long windowMs = 60000)
        {
            _missesToRecover = Math.Max(1, missesToRecover);
            _recoverCooldownMs = Math.Max(0, recoverCooldownMs);
            _maxRecoveriesPerWindow = Math.Max(1, maxRecoveriesPerWindow);
            _windowMs = Math.Max(1000, windowMs);
        }

        /// <summary>
        /// 清除连续失败计数（例如窗口被全屏应用遮挡、任务栏自动隐藏时应调用）。
        /// </summary>
        public void Reset() => _consecutiveMisses = 0;

        /// <summary>
        /// 记录一次检测结果；返回 true 表示应重建任务栏窗口。
        /// </summary>
        /// <param name="looksDisplayed">屏幕抓图与自绘内容一致。</param>
        /// <param name="hasContent">窗口有可判定的自绘内容。</param>
        /// <param name="nowMs">单调递增的毫秒时间戳。</param>
        public bool Report(bool looksDisplayed, bool hasContent, long nowMs)
        {
            if (!hasContent || looksDisplayed)
            {
                _consecutiveMisses = 0;
                return false;
            }

            if (_consecutiveMisses < _missesToRecover)
            {
                _consecutiveMisses++;
            }

            if (_consecutiveMisses < _missesToRecover)
            {
                return false;
            }

            _recoveryTimes.RemoveAll(t => nowMs - t > _windowMs);
            if (_recoveryTimes.Count >= _maxRecoveriesPerWindow)
            {
                // 窗口期内次数用尽：保留已满足的失败计数，窗口滑过后下一次检测即可重试
                return false;
            }

            if (_recoveryTimes.Count > 0 && nowMs - _recoveryTimes[_recoveryTimes.Count - 1] < _recoverCooldownMs)
            {
                // 冷却期内：保持失败计数，冷却结束后下一次检测即可重试
                return false;
            }

            _recoveryTimes.Add(nowMs);
            _consecutiveMisses = 0;
            return true;
        }
    }
}
