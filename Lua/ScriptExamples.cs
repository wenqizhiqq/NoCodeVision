using System;
using System.Collections.Generic;
using System.Linq;

namespace NoCodeVision.Scripting;

/// <summary>「添加脚本流程」对话框里的一个开头：名称、说明、真正写进编辑器的脚本。</summary>
public sealed record ScriptExample(string Key, string Title, string Desc, string Script);

/// <summary>
/// 脚本流程模板的单一数据源。脚本里只使用 LuaDebugHost 真正注册过的接口：
/// print / log / sleep / vision.grab / vision.match / vision.find / plc.write / plc.read，
/// 以及 NLua 自带的 string / table / math / ipairs 等标准库。
/// </summary>
public static class ScriptExamples
{
    public static readonly IReadOnlyList<ScriptExample> All = new[]
    {
        new ScriptExample(
            "lua-empty",
            "空白脚本",
            "只给几行注释，接口怎么调用写在里面。",
            """
            -- 空白脚本：下面这些接口都能直接调用，改掉注释就能跑
            -- print(...)                 打印到「输出」面板
            -- log(...)                   记日志，输出里带 [日志] 前缀
            -- sleep(毫秒)                 等待，比如 sleep(50)
            -- vision.grab()              抓一帧图，成功返回 1
            -- vision.match(模板图)       模板匹配，返回 0~1 的分数
            -- vision.find(模板图)        找目标，返回分数（底层和 match 同一个实现）
            -- plc.write(地址, 值)        写 PLC 寄存器
            -- plc.read(地址)             读 PLC 寄存器，返回读到的值
            -- 标准库也能用：string / table / math / ipairs / pairs / tostring / tonumber ...
            --
            -- 例：抓图 → 匹配 → 判定 → 写 PLC
            -- local ok = vision.grab()
            -- local score = vision.match("tpl_A.png")
            -- print("分数: " .. tostring(score))
            -- if score >= 0.85 then plc.write(200, 1) else plc.write(200, 0) end
            """),

        new ScriptExample(
            "lua-match",
            "示例：匹配分数判定后写PLC",
            "抓图 → 模板匹配 → 分数和阈值比 → 合格写 PLC，不合格复位并打印。",
            """
            -- 示例：抓图 → 模板匹配 → 分数判定 → 写 PLC
            local ok = vision.grab()                  -- 抓一帧图，成功返回 1
            print("抓图结果: " .. tostring(ok))

            local score = vision.match("tpl_A.png")   -- 模板匹配返回 0~1 的分数
            local threshold = 0.85
            print("匹配分数: " .. string.format("%.3f", score))

            if score >= threshold then
                plc.write(200, 1)                     -- 合格：发到位信号
                plc.write(201, math.floor(score * 1000))
                log("合格，已通知机台")
            else
                plc.write(200, 0)                     -- 不合格：复位信号
                plc.write(202, 1)                     -- 报警
                log("不合格，已报警")
            end

            sleep(50)
            """),

        new ScriptExample(
            "lua-loop",
            "示例：连采 10 次取平均",
            "循环抓图、用 find 取分数、累计求平均，再一次性下发结果。",
            """
            -- 示例：连续采 10 次取平均，再一次性下发
            local sum, n = 0, 10
            for i = 1, n do
                vision.grab()
                local s = vision.find("tpl_A.png")    -- find 和 match 都返回分数
                sum = sum + s
                print(string.format("第 %d 次: %.3f", i, s))
                sleep(20)
            end

            local avg = sum / n
            print("平均分数: " .. string.format("%.3f", avg))
            plc.write(210, math.floor(avg * 1000))
            """),

        new ScriptExample(
            "lua-api",
            "示例：全部注册接口过一遍",
            "print / log / sleep / grab / match / find / write / read 一次跑完，看输出就知道返回什么。",
            """
            -- 示例：把脚本流程注册的接口都跑一遍，运行后看「输出」面板
            print("=== 注册接口演示开始 ===")
            log("log：这条会带 [日志] 前缀")

            local grabbed = vision.grab()
            print("vision.grab() = " .. tostring(grabbed))

            local s1 = vision.match("tpl_A.png")
            local s2 = vision.find("tpl_B.png")
            print("vision.match = " .. string.format("%.3f", s1) .. ", vision.find = " .. string.format("%.3f", s2))

            plc.write(200, 1)
            local v = plc.read(200)
            print("plc.read(200) = " .. tostring(v))

            sleep(30)
            print("=== 演示结束 ===")
            """),

        new ScriptExample(
            "lua-plc-wait",
            "示例：等 PLC 到位再放行",
            "先复位，再轮询 plc.read + sleep 等信号，超时就保持停机。",
            """
            -- 示例：等 PLC 到位信号，最多等 1 秒（plc.read + sleep 轮询）
            local addr = 200
            local waited = 0
            plc.write(addr, 0)                        -- 先复位

            while plc.read(addr) ~= 1 and waited < 1000 do
                sleep(50)
                waited = waited + 50
            end

            if plc.read(addr) == 1 then
                print("PLC 已到位，等待 " .. waited .. " ms")
                log("放行")
                plc.write(201, 1)
            else
                print("PLC 未到位，等待超时 " .. waited .. " ms")
                plc.write(201, 0)
            end
            """),

        new ScriptExample(
            "lua-best",
            "示例：连找 5 次取最高分",
            "用 table / ipairs / math 从多次 find 的结果里挑最高分下发 PLC。",
            """
            -- 示例：连找 5 次，取最高分下发（string/table/math 标准库都能用）
            local scores = {}
            for i = 1, 5 do
                vision.grab()
                local s = vision.find("tpl_A.png")
                table.insert(scores, s)
                print(string.format("第 %d 次: %.3f", i, s))
                sleep(20)
            end

            local best = scores[1]
            for _, s in ipairs(scores) do
                if s > best then best = s end
            end

            print("最高分: " .. string.format("%.3f", best))
            plc.write(202, math.floor(best * 1000))
            log("已下发最高分")
            """),
    };

    public static ScriptExample? ByKey(string key)
        => All.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.Ordinal));

    public static bool TryGetScript(string key, out string script)
    {
        var example = ByKey(key);
        script = example?.Script ?? "";
        return example != null;
    }
}
