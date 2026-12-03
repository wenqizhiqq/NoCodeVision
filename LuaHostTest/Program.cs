using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using NoCodeVision.Scripting;

class Program
{
    static readonly List<string> Output = new();
    static List<VarItem> BpVars = new();
    static List<string> BpStack = new();
    static int BpLine = -1;
    static double BpElapsed = 0;
    static volatile bool PausedSeen = false;
    static volatile bool Done = false;

    static LuaDebugHost MakeHost()
    {
        return new LuaDebugHost(
            null,
            s => { lock (Output) Output.Add(s ?? ""); },
            vars => { if (!PausedSeen) { lock (BpVars) { BpVars = new List<VarItem>(vars); } } },
            stack => { if (!PausedSeen) { lock (BpStack) { BpStack = new List<string>(stack); } } },
            line => { if (!PausedSeen) BpLine = line; },
            elapsed => { if (!PausedSeen) BpElapsed = elapsed; },
            (running, paused) => { if (paused) PausedSeen = true; if (!running) Done = true; });
    }

    static void WaitPauseOrDone(int maxMs = 10000)
    {
        int waited = 0;
        while (!PausedSeen && !Done && waited < maxMs) { Thread.Sleep(50); waited += 50; }
    }

    static void WaitDone(int maxMs = 10000)
    {
        int waited = 0;
        while (!Done && waited < maxMs) { Thread.Sleep(50); waited += 50; }
    }

    static string Script() =>
        "-- 用户脚本开始\n" +
        "local count = 0\n" +
        "local name = \"widget\"\n" +
        "for i = 1, 3 do\n" +
        "  count = count + i\n" +
        "  print(\"i=\" .. i .. \" count=\" .. count)\n" +
        "end\n" +
        "local total = count * 2\n" +
        "print(\"total=\" .. total)\n";

    static int Main()
    {
        int fails = 0;
        var script = Script();

        // ---------- 测试1：断点 + 变量采集 ----------
        Console.WriteLine("== 测试1: 断点运行（第6行 count = count + i） ==");
        var host = MakeHost();
        host.SetBreakpoints(new[] { 6 });
        Output.Clear();
        host.Run(script, stepMode: false);
        WaitPauseOrDone();

        bool bpOk = PausedSeen && BpLine == 6;
        Console.WriteLine($"  命中断点行 BpLine={BpLine} (期望6) -> {(bpOk ? "PASS" : "FAIL")}");
        if (!bpOk) fails++;

        var countVar = BpVars.Find(v => v.Name == "count");
        var iVar = BpVars.Find(v => v.Name == "i");
        var nameVar = BpVars.Find(v => v.Name == "name");
        Console.WriteLine($"  局部变量: count={countVar?.Value}(期望1) i={iVar?.Value}(期望1) name={nameVar?.Value}(期望widget) type={countVar?.Type}");
        bool varOk = countVar?.Value == "1" && iVar?.Value == "1" && nameVar?.Value == "widget";
        Console.WriteLine($"  变量采集正确 -> {(varOk ? "PASS" : "FAIL")}");
        if (!varOk) fails++;
        Console.WriteLine($"  调用栈条数={BpStack.Count}, 首帧={(BpStack.Count > 0 ? BpStack[0] : "(空)")}");

        // 断点在第 6 行（循环里），继续后每轮还会再命中，这里模拟用户反复点「继续」
        int resumes = 0;
        while (!Done && resumes < 10)
        {
            if (host.IsPaused) host.Resume();
            Thread.Sleep(60);
            resumes++;
        }
        WaitDone();
        Console.WriteLine($"  恢复后运行结束 -> {(Done ? "PASS" : "FAIL")}");
        if (!Done) fails++;
        Console.WriteLine("  脚本输出:");
        lock (Output) foreach (var o in Output) Console.WriteLine("    " + o);

        // ---------- 测试2：单步执行 ----------
        Console.WriteLine("\n== 测试2: 单步执行 ==");
        PausedSeen = false; Done = false; BpLine = -1; BpVars.Clear(); BpStack.Clear();
        host = MakeHost();
        Output.Clear();
        host.Run(script, stepMode: true);
        WaitPauseOrDone();
        Console.WriteLine($"  单步首停行 BpLine={BpLine} (第一可执行行应为2) -> {(BpLine == 2 ? "PASS" : "INFO")}");
        int steps = 0;
        while (!Done && steps < 20)
        {
            host.Step(script);
            Thread.Sleep(60);
            steps++;
        }
        WaitDone();
        Console.WriteLine($"  单步推进至结束 -> {(Done ? "PASS" : "FAIL")} (步数={steps})");
        if (!Done) fails++;

        // ---------- 测试3：停止中断 ----------
        Console.WriteLine("\n== 测试3: 停止中断 ==");
        PausedSeen = false; Done = false;
        host = MakeHost();
        Output.Clear();
        host.Run(script, stepMode: false);
        Thread.Sleep(150);
        host.Stop();
        WaitDone();
        Console.WriteLine($"  停止后运行结束 -> {(Done ? "PASS" : "FAIL")}");
        if (!Done) fails++;

        // ---------- 测试4：每个示例模板都能真正跑通 ----------
        Console.WriteLine("\n== 测试4：脚本流程示例模板逐个运行 ==");
        var allOutput = new StringBuilder();
        foreach (var ex in ScriptExamples.All)
        {
            PausedSeen = false; Done = false; BpVars.Clear(); BpStack.Clear();
            var exHost = MakeHost();
            Output.Clear();

            var syntaxErr = LuaDebugHost.CheckSyntax(ex.Script);
            exHost.Run(ex.Script, stepMode: false);
            WaitDone(6000);

            string text;
            lock (Output) text = string.Join("\n", Output);
            allOutput.Append(text).Append('\n');

            bool bad = text.Contains("attempt to call a nil value", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("[错误]", StringComparison.Ordinal);
            bool ok = syntaxErr == null && Done && !bad;
            Console.WriteLine($"  {ex.Key} ({ex.Title}) -> {(ok ? "PASS" : "FAIL")}");
            if (!ok)
            {
                fails++;
                if (syntaxErr != null) Console.WriteLine("    语法: " + syntaxErr);
                Console.WriteLine(text);
            }
        }

        // ---------- 测试5：所有注册接口都被示例真正调用过 ----------
        Console.WriteLine("\n== 测试5：注册接口覆盖检查 ==");
        string output = allOutput.ToString();
        (string Api, string Marker)[] markers =
        {
            ("print", "=== 注册接口演示开始 ==="),
            ("log", "[日志]"),
            ("sleep", "=== 演示结束 ==="),
            ("vision.grab", "vision.grab() = 1"),
            ("vision.match", "vision.match = "),
            ("vision.find", "vision.find = "),
            ("plc.write", "[plc.write] addr=200 value=1"),
            ("plc.read", "plc.read(200) = 0"),
        };
        foreach (var (api, marker) in markers)
        {
            bool ok = output.Contains(marker, StringComparison.Ordinal);
            Console.WriteLine($"  {api} -> {(ok ? "PASS" : "FAIL")}");
            if (!ok) fails++;
        }

        // ---------- 测试6：单步暂停的时间不能算进行耗时 ----------
        Console.WriteLine("\n== 测试6：单步暂停不计入行耗时 ==");
        var elapsedLog = new List<double>();
        bool done2 = false, paused2 = false;
        var h2 = new LuaDebugHost(null, _ => { }, _ => { }, _ => { }, _ => { },
            ms => { lock (elapsedLog) elapsedLog.Add(ms); },
            (running, paused) => { if (paused) paused2 = true; if (!running) done2 = true; });
        const string stepScript = "local a = 1\nprint(a)\nlocal b = 2\nprint(b)\n";
        h2.Run(stepScript, true);
        int guard = 0;
        while (!paused2 && guard++ < 100) Thread.Sleep(20);
        Thread.Sleep(400);   // 模拟人停下来看了 400ms
        for (int i = 0; i < 30 && !done2; i++) { h2.Step(stepScript); Thread.Sleep(30); }
        int waited = 0;
        while (!done2 && waited++ < 200) Thread.Sleep(20);
        double[] deltas;
        lock (elapsedLog) deltas = elapsedLog.Skip(1).Select((v, i) => v - elapsedLog[i]).ToArray();
        bool timingOk = deltas.Length > 0 && deltas.All(d => d >= 0 && d < 100);
        string maxMs = deltas.Length > 0 ? deltas.Max().ToString("F1") : "0";
        Console.WriteLine($"  暂停 400ms 后相邻行耗时差最大 {maxMs} ms -> {(timingOk ? "PASS" : "FAIL")}");
        if (!timingOk) fails++;

        Console.WriteLine($"\n========== 结果: {(fails == 0 ? "全部通过 ✅" : fails + " 项失败 ❌")} ==========");
        return fails == 0 ? 0 : 1;
    }
}
// 温启志：18719361399  混淆: 温j启b志s：n1n8j7a1o9n3c6p1i3d9y9
