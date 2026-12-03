using System;
using System.Collections.Generic;
using System.Linq;

namespace NoCodeVision.Editing;

/// <summary>补全/着色用的符号种类。</summary>
public enum SymbolKind
{
    Keyword,
    Function,
    Module,
    Field,
    Variable,
    Snippet,
}

/// <summary>编辑器认识的一个 Lua 名字（函数、模块、变量、片段都算）。</summary>
public sealed class LuaSymbol
{
    public LuaSymbol(string name, SymbolKind kind, string signature, string description, string? insertText = null)
    {
        Name = name;
        Kind = kind;
        Signature = signature;
        Description = description;
        InsertText = insertText;
    }

    public string Name { get; }
    public SymbolKind Kind { get; }
    /// <summary>括号里要填什么，例如 vision.match(tpl)。</summary>
    public string Signature { get; }
    /// <summary>一句大白话说明。</summary>
    public string Description { get; }
    /// <summary>插入到编辑器里的文本（为空就插 Name）；\u0001 表示插完光标停在哪。</summary>
    public string? InsertText { get; }
}

/// <summary>
/// 脚本流程里能直接调用的东西，供语法着色、智能提示、悬停说明共用。
/// 只列 LuaDebugHost 里真正注册过的函数，写错名字运行时会报“没这个函数”。
/// </summary>
public static class LuaApi
{
    /// <summary>插入片段里表示「光标停这里」的标记。</summary>
    public const char CaretMarker = '\u0001';

    public static readonly string[] Keywords =
    {
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto",
        "if", "in", "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while"
    };

    private static LuaSymbol F(string name, string signature, string desc, string? insert = null)
        => new(name, SymbolKind.Function, signature, desc, insert);

    private static LuaSymbol M(string name, string signature, string desc)
        => new(name, SymbolKind.Module, signature, desc);

    private static LuaSymbol S(string name, string title, string body)
        => new(name, SymbolKind.Snippet, title, "点一下插进编辑器", body);

    private static readonly List<LuaSymbol> GlobalsList = new()
    {
        F("print", "print(...)", "在脚本输出里打一句话，调试最常用"),
        F("log", "log(...)", "记一条日志（和 print 差不多，会进日志面板）"),
        F("sleep", "sleep(毫秒)", "停下来等一会儿，比如 sleep(500) 等半秒"),
        M("vision", "vision", "视觉功能：拍照、找图、拿分数"),
        M("plc", "plc", "和 PLC 打交道：读写寄存器"),
        M("string", "string", "字符串处理：拼接、截取、格式化"),
        M("table", "table", "表（数组）操作：插入、删除、排序"),
        M("math", "math", "数学计算：取整、开方、最大最小"),
        F("type", "type(值)", "看这个值是什么类型：nil / number / string / table / function"),
        F("tostring", "tostring(值)", "把任意值变成字符串"),
        F("tonumber", "tonumber(值 [, 进制])", "把字符串变成数字，变不了就返回 nil"),
        F("pairs", "pairs(表)", "遍历表里的所有键值对：for k, v in pairs(t) do"),
        F("ipairs", "ipairs(表)", "按 1、2、3… 的顺序遍历数组"),
        F("select", "select(第几个, ...)", "取变长参数里的第几个；select('#', ...) 取个数"),
        F("assert", "assert(条件 [, 提示])", "条件不成立就报错停下"),
        F("error", "error(提示)", "主动报一个错，后面的代码不跑了"),
        F("pcall", "pcall(函数, ...)", "调用函数，出错了不崩，返回 成功?, 结果"),
        F("require", "require(名字)", "加载一个模块"),
    };

    private static readonly Dictionary<string, List<LuaSymbol>> Members = new(StringComparer.Ordinal)
    {
        ["vision"] = new()
        {
            F("match", "vision.match(模板图)", "拿模板图去当前图里找，返回相似分数 0~1（越大越像）"),
            F("find", "vision.find(模板图)", "和 match 一样：找模板在哪，返回分数"),
            F("grab", "vision.grab()", "拍一张图 / 取当前图，成功返回 1"),
        },
        ["plc"] = new()
        {
            F("write", "plc.write(地址, 数值)", "往 PLC 的寄存器里写一个数"),
            F("read", "plc.read(地址)", "读 PLC 寄存器，返回读到的数"),
        },
        ["string"] = new()
        {
            F("format", "string.format(格式, ...)", "按格式拼字符串，例如 string.format('%.2f', 1.234)='1.23'"),
            F("sub", "string.sub(s, 起, 止)", "截取一段字符"),
            F("find", "string.find(s, 要找的)", "找子串，返回起始位置"),
            F("len", "string.len(s)", "字符串长度"),
            F("rep", "string.rep(s, n)", "把字符串重复 n 遍"),
            F("upper", "string.upper(s)", "转成大写"),
            F("lower", "string.lower(s)", "转成小写"),
        },
        ["table"] = new()
        {
            F("insert", "table.insert(t, 值)", "往表末尾加一个"),
            F("remove", "table.remove(t [, i])", "删掉表里第 i 个（不填就删最后一个）"),
            F("concat", "table.concat(t [, 分隔符])", "把表拼成一个字符串"),
            F("sort", "table.sort(t)", "从小到大排序"),
        },
        ["math"] = new()
        {
            F("floor", "math.floor(x)", "向下取整：3.7→3"),
            F("ceil", "math.ceil(x)", "向上取整：3.1→4"),
            F("abs", "math.abs(x)", "取绝对值"),
            F("max", "math.max(a, b, ...)", "取最大值"),
            F("min", "math.min(a, b, ...)", "取最小值"),
            F("sqrt", "math.sqrt(x)", "开平方"),
            F("pi", "math.pi", "圆周率 3.14159…"),
        },
    };

    /// <summary>常用代码骨架，点一下插进去再改。</summary>
    public static readonly List<LuaSymbol> Snippets = new()
    {
        S("if", "如果……就……", "if " + CaretMarker + " then\n    \nend"),
        S("ifelse", "如果……否则……", "if " + CaretMarker + " then\n    \nelse\n    \nend"),
        S("for", "数着循环 N 次", "for i = 1, " + CaretMarker + " do\n    \nend"),
        S("fori", "遍历数组", "for i, v in ipairs(" + CaretMarker + ") do\n    \nend"),
        S("forp", "遍历表", "for k, v in pairs(" + CaretMarker + ") do\n    \nend"),
        S("while", "满足条件就一直做", "while " + CaretMarker + " do\n    \nend"),
        S("function", "定义一个功能", "function " + CaretMarker + "()\n    \nend"),
        S("local function", "定义一个本段用的功能", "local function " + CaretMarker + "()\n    \nend"),
    };

    public static IReadOnlyList<LuaSymbol> Globals => GlobalsList;

    public static IEnumerable<string> ModuleNames => Members.Keys;

    public static bool TryGetMembers(string module, out List<LuaSymbol> members)
        => Members.TryGetValue(module ?? "", out members!);

    /// <summary>能不能在 “vision.” 后面提示成员。</summary>
    public static bool IsModule(string name) => Members.ContainsKey(name ?? "");

    /// <summary>按名字查（先全局，再各模块成员），悬停说明用。</summary>
    public static LuaSymbol? Find(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var hit = GlobalsList.FirstOrDefault(s => s.Name == name);
        if (hit != null) return hit;
        foreach (var list in Members.Values)
        {
            var m = list.FirstOrDefault(s => s.Name == name);
            if (m != null) return m;
        }
        return null;
    }

    public static LuaSymbol? FindMember(string module, string member)
    {
        if (string.IsNullOrEmpty(module) || string.IsNullOrEmpty(member)) return null;
        return Members.TryGetValue(module, out var list) ? list.FirstOrDefault(s => s.Name == member) : null;
    }

    /// <summary>模块成员的名字，例如 vision → match/find/grab。</summary>
    public static IReadOnlyList<string> MemberNames(string module)
        => Members.TryGetValue(module ?? "", out var list) ? list.Select(s => s.Name).ToList() : Array.Empty<string>();
}
