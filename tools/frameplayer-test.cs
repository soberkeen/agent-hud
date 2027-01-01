// FramePlayer 回归测试：与 agent-hud.cs 同编译（-main:TestMain），覆盖 GIF 帧组物化、逐毫秒帧序号、循环回绕、
// 部分帧防御、切表竞态、素材缺失兜底。构建运行：pwsh -File tools\frameplayer-test.ps1（退出码 0=全过）
using System;
using System.Linq;
using System.Reflection;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using AgentHud;

class TestMain
{
    static int fail;
    [STAThread]
    static int Main(string[] a)
    {
        // 1) 真实 GIF：物化 96×96、帧数、累计延时
        FramePlayer p = new FramePlayer("anim-df-", 74, "Icon.Dafeiyu.png");
        WaitUntil(delegate { return Get<object>(p, "_frames") != null; });
        BitmapSource[] f = Get<BitmapSource[]>(p, "_frames");
        int[] cum = Get<int[]>(p, "_cum");
        int loop = Get<int>(p, "_loopMs");
        Console.WriteLine("normal: frames=" + f.Length + " loopMs=" + loop + " frame0=" + f[0].PixelWidth + "x" + f[0].PixelHeight + " frozen=" + f[0].IsFrozen + " fmt=" + f[0].Format);
        Check(f.Length > 10, "gif frames loaded");
        Check(f.All(b => b.PixelWidth == 96 && b.PixelHeight == 96 && b.IsFrozen), "all frames materialized 96x96 and frozen");
        Check(cum.Last() == loop && cum.SequenceEqual(cum.OrderBy(x => x)) && cum.Distinct().Count() == cum.Length, "cum strictly increasing, last == loop");

        // 2) Advance 逐毫扫三个循环：帧序号必须精确落在 [cum[i-1], cum[i])
        int bad = 0, changes = 0, last = -1;
        for (int t = 0; t < loop * 3; t++)
        {
            p.Advance(t);
            int cur = Get<int>(p, "_cur");
            if (cur != Expect(cum, t % loop)) { if (bad < 5) Console.WriteLine("  mismatch t=" + t + " cur=" + cur + " expect=" + Expect(cum, t % loop)); bad++; }
            if (cur != last) { changes++; last = cur; }
        }
        Check(bad == 0, "Advance exact at every ms (bad=" + bad + ")");
        Check(changes == f.Length * 3, "three loops show every frame each time (changes=" + changes + " expect=" + f.Length * 3 + ")");
        p.Advance(-5000); p.Advance(int.MaxValue - 1); Check(Get<int>(p, "_cur") >= 0, "negative / huge elapsed tolerated");

        // 3) daze（部分帧 GIF）：防御后所有帧同为 96×96
        int before = f.Length;
        p.SetSheet("daze");
        WaitUntil(delegate { return Get<int>(p, "_cur") == -1 && Get<object>(p, "_frames") != null && Get<BitmapSource[]>(p, "_frames").Length != before; });
        BitmapSource[] fz = Get<BitmapSource[]>(p, "_frames");
        Check(fz.All(b => b.PixelWidth == 96 && b.PixelHeight == 96), "daze all frames 96x96 (partial-frame defense)");
        Check(fz.Length == 41, "daze composite gif has 41 frames, got " + fz.Length);

        // 4) 切表竞态：连切两次，最终帧组必须是最后请求的表
        p.SetSheet("worry"); p.SetSheet("normal");
        WaitUntil(delegate { return Get<int>(p, "_cur") == -1 && Get<string>(p, "_sheet") == "normal" && Get<int>(p, "_loopMs") == loop && Get<BitmapSource[]>(p, "_frames").Length == f.Length; });
        Check(Get<int>(p, "_loopMs") == loop && Get<BitmapSource[]>(p, "_frames").Length == f.Length, "rapid SetSheet race ends on last requested sheet");

        // 5) 素材全缺 → 内嵌静态图标兜底
        FramePlayer q = new FramePlayer("anim-none-", 74, "Icon.Zcode.png");
        WaitUntil(delegate { return Get<object>(q, "_frames") != null; });
        BitmapSource[] fq = Get<BitmapSource[]>(q, "_frames");
        Console.WriteLine("fallback: frames=" + fq.Length + " size=" + fq[0].PixelWidth + "x" + fq[0].PixelHeight);
        Check(fq.Length == 1 && fq[0].PixelWidth == 96 && fq[0].PixelHeight == 96, "fallback icon = single 96px frame");
        q.Advance(5000); Check(Get<int>(q, "_cur") == 0, "static fallback advance ok");

        Console.WriteLine(fail == 0 ? "FRAMEPLAYER_PASS" : "FRAMEPLAYER_FAIL " + fail);
        return fail;
    }

    static int Expect(int[] cum, int t) { int i = Array.BinarySearch(cum, t); if (i >= 0) i++; else i = ~i; return Math.Min(i, cum.Length - 1); }
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what); if (!ok) fail++; }
    static T Get<T>(object o, string f) { return (T)o.GetType().GetField(f, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(o); }
    static void WaitUntil(Func<bool> cond, int ms = 20000)
    {
        DispatcherTimer tm = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        DateTime until = DateTime.Now.AddMilliseconds(ms);
        DispatcherFrame frame = new DispatcherFrame();
        tm.Tick += delegate { if (cond() || DateTime.Now > until) frame.Continue = false; };
        tm.Start();
        Dispatcher.PushFrame(frame);
        tm.Stop();
        if (!cond()) { Console.WriteLine("  FAIL wait timeout"); fail++; }
    }
}
