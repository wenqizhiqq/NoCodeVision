using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;

namespace NoCodeVision.Views
{
    // 与加密的 ScriptFlowView.xaml.cs 同属一个 partial 类：补齐 NoCodeMotion Lua 编辑器
    // 已有的「智能插入 / 回撤 / 重做」等交互（加密文件无法直改，故拆到本文件）。
    public partial class ScriptFlowView
    {
        private class ApiItem
        {
            public string Name { get; set; } = "";
            public string Snippet { get; set; } = "";
        }

        private class ApiCat
        {
            public string Name { get; set; } = "";
            public List<ApiItem> Items { get; set; } = new();
        }

        // 智能插入目录：按 NoCodeVision 实际能调的东西分类，条目尽量全（点一下插到光标处）
        private readonly List<ApiCat> _apiCatalog = new()
        {
            new ApiCat { Name = "视觉 vision", Items = new() {
                new ApiItem { Name = "grab() 拍一张图", Snippet = "vision.grab()" },
                new ApiItem { Name = "match(模板) 找模板", Snippet = "vision.match(\"tpl_A.png\")" },
                new ApiItem { Name = "find(模板) 找目标", Snippet = "vision.find(\"tpl_A.png\")" },
                new ApiItem { Name = "抓图 + 匹配，拿分数", Snippet = "vision.grab()\nlocal score = vision.match(\"tpl_A.png\")" },
                new ApiItem { Name = "拿分数并打印", Snippet = "local score = vision.match(\"tpl_A.png\")\nprint(\"分数: \" .. tostring(score))" },
                new ApiItem { Name = "格式化打印分数", Snippet = "local score = vision.match(\"tpl_A.png\")\nprint(string.format(\"分数: %.3f\", score))" },
                new ApiItem { Name = "分数过阈值才放行", Snippet = "local score = vision.match(\"tpl_A.png\")\nif score >= 0.85 then\n    print(\"合格\")\nelse\n    print(\"不合格\")\nend" },
            }},
            new ApiCat { Name = "PLC plc", Items = new() {
                new ApiItem { Name = "write(地址, 值)", Snippet = "plc.write(200, 1)" },
                new ApiItem { Name = "read(地址)", Snippet = "plc.read(200)" },
                new ApiItem { Name = "读进来再判断", Snippet = "local v = plc.read(200)\nif v == 1 then\n    print(\"已到位\")\nend" },
                new ApiItem { Name = "读进来并打印", Snippet = "local v = plc.read(200)\nprint(\"PLC[200] = \" .. tostring(v))" },
                new ApiItem { Name = "先复位再写", Snippet = "plc.write(200, 0)\nsleep(20)\nplc.write(200, 1)" },
                new ApiItem { Name = "等到 1（最多 1 秒）", Snippet = "local n = 0\nwhile plc.read(200) ~= 1 and n < 1000 do\n    sleep(50)\n    n = n + 50\nend" },
                new ApiItem { Name = "下发分数(放大1000倍)", Snippet = "local score = vision.match(\"tpl_A.png\")\nplc.write(201, math.floor(score * 1000))" },
            }},
            new ApiCat { Name = "打印 / 等待", Items = new() {
                new ApiItem { Name = "print(...) 打一句话", Snippet = "print(\"hello\")" },
                new ApiItem { Name = "print 多参数", Snippet = "print(\"分数\", score, \"合格\", true)" },
                new ApiItem { Name = "log(...) 记日志", Snippet = "log(\"检查完成\")" },
                new ApiItem { Name = "log 多参数", Snippet = "log(\"结果\", score)" },
                new ApiItem { Name = "sleep(ms) 等一会", Snippet = "sleep(50)" },
                new ApiItem { Name = "sleep 1 秒", Snippet = "sleep(1000)" },
                new ApiItem { Name = "拼接并打印", Snippet = "print(\"结果: \" .. tostring(score))" },
                new ApiItem { Name = "格式化打印", Snippet = "print(string.format(\"%.3f\", score))" },
            }},
            new ApiCat { Name = "全局函数", Items = new() {
                new ApiItem { Name = "type 看类型", Snippet = "print(type(score))" },
                new ApiItem { Name = "tostring 转字符串", Snippet = "tostring(score)" },
                new ApiItem { Name = "tonumber 转数字", Snippet = "tonumber(\"3.14\")" },
                new ApiItem { Name = "ipairs 顺序遍历", Snippet = "for i, v in ipairs(list) do\n    print(i, v)\nend" },
                new ApiItem { Name = "pairs 遍历键值", Snippet = "for k, v in pairs(t) do\n    print(k, v)\nend" },
                new ApiItem { Name = "select 取变长参数", Snippet = "select(1, ...)" },
                new ApiItem { Name = "assert 断言", Snippet = "assert(score >= 0, \"分数不能为负\")" },
                new ApiItem { Name = "error 主动报错", Snippet = "error(\"模板没找到\")" },
                new ApiItem { Name = "pcall 安全调用", Snippet = "local ok, err = pcall(function()\n    \nend)" },
                new ApiItem { Name = "require 加载模块", Snippet = "require(\"模块名\")" },
            }},
            new ApiCat { Name = "字符串 string", Items = new() {
                new ApiItem { Name = "format 格式化", Snippet = "string.format(\"%.2f\", 1.234)" },
                new ApiItem { Name = "sub 截一段", Snippet = "string.sub(s, 1, 4)" },
                new ApiItem { Name = "len 长度", Snippet = "string.len(s)" },
                new ApiItem { Name = "find 找子串", Snippet = "string.find(s, \"abc\")" },
                new ApiItem { Name = "match 模式匹配", Snippet = "string.match(s, \"%d+\")" },
                new ApiItem { Name = "gsub 替换", Snippet = "string.gsub(s, \"old\", \"new\")" },
                new ApiItem { Name = "reverse 反转", Snippet = "string.reverse(s)" },
                new ApiItem { Name = "rep 重复", Snippet = "string.rep(s, 3)" },
                new ApiItem { Name = "upper 转大写", Snippet = "string.upper(s)" },
                new ApiItem { Name = "lower 转小写", Snippet = "string.lower(s)" },
                new ApiItem { Name = "byte 取字符码", Snippet = "string.byte(s, 1)" },
                new ApiItem { Name = "char 码转字符", Snippet = "string.char(65)" },
            }},
            new ApiCat { Name = "表 table", Items = new() {
                new ApiItem { Name = "insert 加一个", Snippet = "table.insert(list, v)" },
                new ApiItem { Name = "remove 删一个", Snippet = "table.remove(list, 1)" },
                new ApiItem { Name = "concat 拼成字符串", Snippet = "table.concat(list, \",\")" },
                new ApiItem { Name = "sort 排序", Snippet = "table.sort(list)" },
                new ApiItem { Name = "unpack 展开成参数", Snippet = "print(table.unpack(list))" },
                new ApiItem { Name = "清空表", Snippet = "for k in pairs(list) do list[k] = nil end" },
                new ApiItem { Name = "取最大值", Snippet = "local best = list[1]\nfor _, v in ipairs(list) do\n    if v > best then best = v end\nend" },
                new ApiItem { Name = "遍历 pairs", Snippet = "for k, v in pairs(t) do\n    print(k, v)\nend" },
            }},
            new ApiCat { Name = "计算 math", Items = new() {
                new ApiItem { Name = "floor 向下取整", Snippet = "math.floor(x)" },
                new ApiItem { Name = "ceil 向上取整", Snippet = "math.ceil(x)" },
                new ApiItem { Name = "abs 绝对值", Snippet = "math.abs(x)" },
                new ApiItem { Name = "sqrt 开方", Snippet = "math.sqrt(x)" },
                new ApiItem { Name = "max 取最大", Snippet = "math.max(a, b)" },
                new ApiItem { Name = "min 取最小", Snippet = "math.min(a, b)" },
                new ApiItem { Name = "pi 圆周率", Snippet = "math.pi" },
                new ApiItem { Name = "huge 最大数", Snippet = "math.huge" },
                new ApiItem { Name = "fmod 取余", Snippet = "math.fmod(10, 3)" },
                new ApiItem { Name = "random 随机数", Snippet = "math.random(1, 100)" },
                new ApiItem { Name = "randomseed 设种子", Snippet = "math.randomseed(os.time())" },
                new ApiItem { Name = "sin / cos / tan", Snippet = "local s, c, t = math.sin(x), math.cos(x), math.tan(x)" },
                new ApiItem { Name = "四舍五入", Snippet = "math.floor(x + 0.5)" },
            }},
            new ApiCat { Name = "流程写法", Items = new() {
                new ApiItem { Name = "if 如果就", Snippet = "if 条件 then\n    \nend" },
                new ApiItem { Name = "if-else 如果否则", Snippet = "if 条件 then\n    \nelse\n    \nend" },
                new ApiItem { Name = "elseif 多分支", Snippet = "if 条件1 then\n    \nelseif 条件2 then\n    \nelse\n    \nend" },
                new ApiItem { Name = "for 数着循环", Snippet = "for i = 1, 10 do\n    \nend" },
                new ApiItem { Name = "for 倒着循环", Snippet = "for i = 10, 1, -1 do\n    \nend" },
                new ApiItem { Name = "while 一直循环", Snippet = "while 条件 do\n    \nend" },
                new ApiItem { Name = "repeat 直到", Snippet = "repeat\n    \nuntil 条件" },
                new ApiItem { Name = "function 定义功能", Snippet = "function 名字(a)\n    return a\nend" },
                new ApiItem { Name = "local function 本段功能", Snippet = "local function 名字(a)\n    return a\nend" },
                new ApiItem { Name = "return 返回结果", Snippet = "return 结果" },
                new ApiItem { Name = "local 声明变量", Snippet = "local 名字 = 0" },
                new ApiItem { Name = "break 跳出循环", Snippet = "break" },
                new ApiItem { Name = "and / or 多条件", Snippet = "if a and b or c then\n    \nend" },
            }},
            new ApiCat { Name = "常用整段", Items = new() {
                new ApiItem { Name = "全部注册接口演示", Snippet = NoCodeVision.Scripting.ScriptExamples.ByKey("lua-api")?.Script ?? "" },
                new ApiItem { Name = "示例：匹配判定写 PLC", Snippet = NoCodeVision.Scripting.ScriptExamples.ByKey("lua-match")?.Script ?? "" },
                new ApiItem { Name = "示例：连采 10 次取平均", Snippet = NoCodeVision.Scripting.ScriptExamples.ByKey("lua-loop")?.Script ?? "" },
                new ApiItem { Name = "示例：等 PLC 到位再放行", Snippet = NoCodeVision.Scripting.ScriptExamples.ByKey("lua-plc-wait")?.Script ?? "" },
                new ApiItem { Name = "示例：连找 5 次取最高分", Snippet = NoCodeVision.Scripting.ScriptExamples.ByKey("lua-best")?.Script ?? "" },
                new ApiItem { Name = "拍照 → 匹配 → 判合格 → 写 PLC", Snippet = "local score = vision.match(\"tpl_A.png\")\nif score >= 0.85 then\n    plc.write(200, 1)\nelse\n    plc.write(200, 0)\nend" },
                new ApiItem { Name = "循环 10 次，每次等 100ms", Snippet = "for i = 1, 10 do\n    print(i)\n    sleep(100)\nend" },
                new ApiItem { Name = "读 PLC 等到 1（最多等 1 秒）", Snippet = "local t = 0\nwhile plc.read(200) ~= 1 and t < 1000 do\n    sleep(50)\n    t = t + 50\nend\nprint(\"等了 \" .. t .. \" ms\")" },
                new ApiItem { Name = "打印整个表", Snippet = "for i, v in ipairs(list) do\n    print(i, tostring(v))\nend" },
                new ApiItem { Name = "求表里的平均值", Snippet = "local sum = 0\nfor _, v in ipairs(list) do sum = sum + v end\nlocal avg = #list > 0 and sum / #list or 0\nprint(\"平均: \" .. string.format(\"%.3f\", avg))" },
            }},
        };

        private void Partial_Loaded(object sender, RoutedEventArgs e)
        {
            if (FuncList != null && FuncList.ItemsSource == null)
            {
                FuncList.ItemsSource = _apiCatalog;
                if (_apiCatalog.Count > 0)
                    FuncList.SelectedIndex = 0;
            }
        }

        private void FuncList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (FuncList?.SelectedItem is ApiCat cat && NameList != null)
                NameList.ItemsSource = cat.Items;
        }

        private void NameList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (NameList?.SelectedItem is ApiItem item && Editor != null)
            {
                Editor.Document.Insert(Editor.CaretOffset, item.Snippet);
                Editor.Focus();
            }
        }

        private void Undo_Click(object sender, RoutedEventArgs e) => Editor?.Undo();
        private void Redo_Click(object sender, RoutedEventArgs e) => Editor?.Redo();
    }
}
// 温启志：18719361399  混淆: 温k启c志a：w1a8u7x1w9d3r6a1j3o9v9
