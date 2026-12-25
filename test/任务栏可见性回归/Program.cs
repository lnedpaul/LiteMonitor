using LiteMonitor.src.UI.Helpers;

internal static class Program
{
    private static int _failed;

    private static void Check(string name, bool actual, bool expected)
    {
        bool ok = actual == expected;
        if (!ok) _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  expected={expected} actual={actual}");
    }

    private static void CheckInt(string name, int actual, int expected)
    {
        bool ok = actual == expected;
        if (!ok) _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  expected={expected} actual={actual}");
    }

    private static byte[] Buffer(int w, int h, byte r, byte g, byte b)
    {
        var buf = new byte[w * h * 4];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = b;
            buf[i + 1] = g;
            buf[i + 2] = r;
            buf[i + 3] = 255;
        }
        return buf;
    }

    private static void SetPixel(byte[] buf, int w, int x, int y, byte r, byte g, byte b)
    {
        int i = (y * w + x) * 4;
        buf[i] = b;
        buf[i + 1] = g;
        buf[i + 2] = r;
        buf[i + 3] = 255;
    }

    private static readonly byte KeyR = 40, KeyG = 40, KeyB = 41;

    private static byte[] OwnWithInk(int w, int h, int ink, byte r = 120, byte g = 255, byte b = 180)
    {
        var own = Buffer(w, h, KeyR, KeyG, KeyB);
        for (int n = 0; n < ink; n++)
        {
            SetPixel(own, w, n % w, n / w, r, g, b);
        }
        return own;
    }

    private static void TestPixelComparison()
    {
        const int w = 16, h = 4; // 64 pixels
        var own = OwnWithInk(w, h, 20);

        // 屏幕与自绘完全一致 -> 显示正常
        var screenSame = (byte[])own.Clone();
        var v1 = TaskbarVisibilityProbe.Compare(own, screenSame, w, h, KeyR, KeyG, KeyB);
        CheckInt("visible.ink", v1.InkPixels, 20);
        CheckInt("visible.matched", v1.MatchedPixels, 20);
        Check("visible.hasContent", v1.HasContent, true);
        Check("visible.looksDisplayed", v1.LooksDisplayed, true);

        // 屏幕只有任务栏背景（复现运行中窗口标志可见但屏幕不显示）-> 判定不可见
        var screenBg = Buffer(w, h, 54, 32, 22);
        var v2 = TaskbarVisibilityProbe.Compare(own, screenBg, w, h, KeyR, KeyG, KeyB);
        CheckInt("hidden.matched", v2.MatchedPixels, 0);
        Check("hidden.hasContent", v2.HasContent, true);
        Check("hidden.looksDisplayed", v2.LooksDisplayed, false);

        // 自绘内容太少（<12 像素）视为“暂无内容”，不触发重建
        var ownFew = OwnWithInk(w, h, 5);
        var v3 = TaskbarVisibilityProbe.Compare(ownFew, screenBg, w, h, KeyR, KeyG, KeyB);
        CheckInt("few.ink", v3.InkPixels, 5);
        Check("few.hasContent", v3.HasContent, false);
        Check("few.looksDisplayed", v3.LooksDisplayed, true);

        // 色键容差：与色键相差 4 以内忽略，相差 5 计入内容
        var ownKey = Buffer(w, h, KeyR, KeyG, KeyB);
        SetPixel(ownKey, w, 0, 0, (byte)(KeyR + 4), KeyG, KeyB);
        SetPixel(ownKey, w, 1, 0, (byte)(KeyR + 5), KeyG, KeyB);
        var v4 = TaskbarVisibilityProbe.Compare(ownKey, ownKey, w, h, KeyR, KeyG, KeyB);
        CheckInt("keyTolerance.ink", v4.InkPixels, 1);

        // 匹配容差：每通道差 28 以内算匹配，差 29 不算
        var ownTol = OwnWithInk(w, h, 20, 100, 100, 100);
        var screenTol = (byte[])ownTol.Clone();
        for (int n = 0; n < 20; n++)
        {
            int x = n % w, y = n / w;
            // 10 个在容差内，10 个超出容差
            byte v = (byte)(n < 10 ? 128 : 129);
            SetPixel(screenTol, w, x, y, v, 100, 100);
        }
        var v5 = TaskbarVisibilityProbe.Compare(ownTol, screenTol, w, h, KeyR, KeyG, KeyB);
        CheckInt("matchTolerance.matched", v5.MatchedPixels, 10);

        // 阈值 40%：20 个内容像素中 8 个匹配 -> true；7 个匹配 -> false
        var ownTh = OwnWithInk(w, h, 20, 100, 100, 100);
        var screen8 = Buffer(w, h, 10, 10, 10);
        for (int n = 0; n < 8; n++) SetPixel(screen8, w, n % w, n / w, 100, 100, 100);
        var v6 = TaskbarVisibilityProbe.Compare(ownTh, screen8, w, h, KeyR, KeyG, KeyB);
        CheckInt("threshold40.matched", v6.MatchedPixels, 8);
        Check("threshold40.looksDisplayed", v6.LooksDisplayed, true);

        var screen7 = Buffer(w, h, 10, 10, 10);
        for (int n = 0; n < 7; n++) SetPixel(screen7, w, n % w, n / w, 100, 100, 100);
        var v7 = TaskbarVisibilityProbe.Compare(ownTh, screen7, w, h, KeyR, KeyG, KeyB);
        Check("threshold40Below.looksDisplayed", v7.LooksDisplayed, false);
    }

    private static void TestWatchdog()
    {
        // 默认：连续 2 次失败才触发，冷却 8s，60s 内最多 3 次
        var dog = new TaskbarVisibilityWatchdog();

        Check("dog.miss1", dog.Report(false, true, 1000), false);
        Check("dog.miss2Recover", dog.Report(false, true, 2000), true);
        CheckInt("dog.resetAfterRecover", dog.ConsecutiveMisses, 0);

        // 冷却期内即使连续失败也不再重建
        Check("dog.coolMiss1", dog.Report(false, true, 3000), false);
        Check("dog.coolMiss2", dog.Report(false, true, 4000), false);
        Check("dog.coolBlocked", dog.Report(false, true, 9000), false);
        CheckInt("dog.missesKept", dog.ConsecutiveMisses, 2);

        // 冷却结束后的下一次检测立即重试
        Check("dog.afterCooldown", dog.Report(false, true, 10001), true);

        // 第 3 次（60s 窗口内最后一次）
        Check("dog.miss1b", dog.Report(false, true, 15000), false);
        Check("dog.recover3", dog.Report(false, true, 18001), true);

        // 60s 窗口内次数用尽：即使过了冷却也不再重建
        Check("dog.capBlocked1", dog.Report(false, true, 30000), false);
        Check("dog.capBlocked2", dog.Report(false, true, 31000), false);

        // 窗口滑过后（t=2000 的记录已超过 60s）重新允许
        Check("dog.afterWindowRecover", dog.Report(false, true, 62001), true);

        // 显示正常会清零连续失败计数
        var dog2 = new TaskbarVisibilityWatchdog();
        Check("dog2.miss1", dog2.Report(false, true, 1000), false);
        CheckInt("dog2.misses", dog2.ConsecutiveMisses, 1);
        Check("dog2.visible", dog2.Report(true, true, 1500), false);
        CheckInt("dog2.resetByVisible", dog2.ConsecutiveMisses, 0);
        Check("dog2.missAgain", dog2.Report(false, true, 2000), false);
        Check("dog2.needTwoAgain", dog2.Report(false, true, 2500), true);

        // 无内容或调用方 Reset 均不累计
        var dog3 = new TaskbarVisibilityWatchdog();
        Check("dog3.noContent", dog3.Report(false, false, 1000), false);
        CheckInt("dog3.noContentMisses", dog3.ConsecutiveMisses, 0);
        Check("dog3.miss1", dog3.Report(false, true, 2000), false);
        CheckInt("dog3.misses", dog3.ConsecutiveMisses, 1);
        dog3.Reset();
        CheckInt("dog3.reset", dog3.ConsecutiveMisses, 0);
        Check("dog3.missAgain", dog3.Report(false, true, 3000), false);
        Check("dog3.recover", dog3.Report(false, true, 4000), true);

        // 自定义参数：连续 3 次才触发
        var dog4 = new TaskbarVisibilityWatchdog(missesToRecover: 3, recoverCooldownMs: 0, maxRecoveriesPerWindow: 10, windowMs: 60000);
        Check("dog4.miss1", dog4.Report(false, true, 1000), false);
        Check("dog4.miss2", dog4.Report(false, true, 2000), false);
        Check("dog4.miss3", dog4.Report(false, true, 3000), true);
    }

    private static int Main()
    {
        TestPixelComparison();
        TestWatchdog();
        Console.WriteLine();
        Console.WriteLine(_failed == 0 ? "ALL PASSED" : $"FAILED: {_failed}");
        return _failed == 0 ? 0 : 1;
    }
}
