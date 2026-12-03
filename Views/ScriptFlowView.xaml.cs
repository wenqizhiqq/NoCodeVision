using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using ICSharpCode.AvalonEdit.Rendering;
using ICSharpCode.AvalonEdit.Search;
using NoCodeVision.Editing;
using NoCodeVision.ViewModels;

namespace NoCodeVision.Views;

/// <summary>
/// 脚本流程视图：基于 AvalonEdit 的 Lua 编辑器，集成 运行/单步/暂停/停止/断点/耗时、
/// 智能提示、变量点击查看、调用栈与输出控制台。
/// </summary>
public partial class ScriptFlowView : UserControl
{
    private FlowViewModel? _vm;
    private CompletionWindow? _completionWindow;
    private SearchPanel? _searchPanel;
    private readonly BreakpointMargin _bpMargin;

    public ScriptFlowView()
    {
        InitializeComponent();
        _bpMargin = new BreakpointMargin(this);
        Editor.TextArea.LeftMargins.Insert(0, _bpMargin);
        Editor.TextArea.TextView.BackgroundRenderers.Add(new CurrentLineBackgroundRenderer(this));
        Editor.TextArea.TextView.BackgroundRenderers.Add(new LineCostBackgroundRenderer(this));
        Editor.SyntaxHighlighting = LoadLuaHighlighting();

        // 从 NoCodeMotion 移植过来的编辑器能力：语义着色 + 自动缩进
        Editor.TextArea.TextView.LineTransformers.Add(new LuaSemanticColorizer());
        Editor.TextArea.IndentationStrategy = new LuaIndentationStrategy();

        Editor.TextChanged += (_, _) =>
        {
            if (_vm?.SelectedFlow != null) _vm.SelectedFlow.ScriptContent = Editor.Text;
        };
        Editor.TextArea.Caret.PositionChanged += (_, _) => UpdateSelectedVariable();
        Editor.TextArea.TextEntered += OnTextEntered;
        Editor.TextArea.PreviewKeyDown += OnPreviewKeyDown;
        Editor.TextArea.PreviewMouseWheel += OnPreviewMouseWheel;

        _searchPanel = SearchPanel.Install(Editor.TextArea);

        DataContextChanged += (_, _) => BindVm();
        Loaded += (_, _) => { BindVm(); if (_vm?.SelectedFlow != null) Editor.Text = _vm.SelectedFlow.ScriptContent ?? ""; };
    }

    private void BindVm()
    {
        if (ReferenceEquals(_vm, DataContext)) return;
        if (_vm != null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = DataContext as FlowViewModel;
        if (_vm != null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            if (_vm.SelectedFlow != null) Editor.Text = _vm.SelectedFlow.ScriptContent ?? "";
        }
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "SelectedFlow")
        {
            Editor.Text = _vm?.SelectedFlow?.ScriptContent ?? "";
        }
        else if (e.PropertyName == "Breakpoints" || e.PropertyName == "CurrentLine" || e.PropertyName == "LineCosts")
        {
            Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
            _bpMargin.InvalidateVisual();
        }
    }

    // ---------- 工具栏按钮 ----------
    private void BreakpointButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.SelectedFlow == null) return;
        int line = Editor.TextArea.Caret.Line;
        _vm.ToggleBreakpointCmd.Execute(line);
    }

    private void FindButton_Click(object sender, RoutedEventArgs e)
    {
        _searchPanel?.Open();
        _searchPanel?.Reactivate();
    }

    private void CompleteButton_Click(object sender, RoutedEventArgs e) => ShowCompletion();

    // ---------- 智能提示 ----------
    private void OnTextEntered(object? sender, TextCompositionEventArgs e)
    {
        if (e.Text == ".")
        {
            ShowMemberCompletion();
            return;
        }
        if (e.Text.Length == 1 && (char.IsLetter(e.Text[0]) || e.Text[0] == '_'))
            ShowWordCompletion();
    }

    /// <summary>取光标前的单词，顺便看前面是不是「模块.」。</summary>
    private (string word, int start, string module) CurrentWord()
    {
        var doc = Editor.Document;
        int off = Editor.TextArea.Caret.Offset;
        int start = off;
        while (start > 0 && IsIdent(doc.GetCharAt(start - 1))) start--;
        string word = doc.GetText(start, off - start);
        string module = "";
        if (start > 1 && doc.GetCharAt(start - 1) == '.')
        {
            int s2 = start - 1;
            while (s2 > 0 && IsIdent(doc.GetCharAt(s2 - 1))) s2--;
            module = doc.GetText(s2, start - 1 - s2);
        }
        return (word, start, module);
    }

    /// <summary>边打字边提示：本文件定义的变量/函数 + 脚本能用的函数 + 关键字。</summary>
    private void ShowWordCompletion()
    {
        if (Editor?.Document == null) return;
        var (word, start, _) = CurrentWord();
        if (word.Length == 0) return;

        var items = new List<LuaCompletionData>();
        foreach (var s in LuaDocumentAnalyzer.Analyze(Editor.Text))
            if (StartsWith(s.Name, word)) items.Add(new LuaCompletionData(s, 2));
        foreach (var s in LuaApi.Globals)
            if (StartsWith(s.Name, word)) items.Add(new LuaCompletionData(s, 1));
        foreach (var k in LuaApi.Keywords)
            if (StartsWith(k, word)) items.Add(new LuaCompletionData(new LuaSymbol(k, SymbolKind.Keyword, k, "Lua 关键字（语法用的词）"), 0));

        OpenCompletion(items, start);
    }

    /// <summary>输入「vision.」之后，提示这个模块里有什么。</summary>
    private void ShowMemberCompletion()
    {
        if (Editor?.Document == null) return;
        var (_, start, module) = CurrentWord();
        if (string.IsNullOrEmpty(module) || !LuaApi.TryGetMembers(module, out var members)) return;
        OpenCompletion(members.Select(m => new LuaCompletionData(m, 1)).ToList(), start);
    }

    /// <summary>工具栏「智能提示」按钮 / Ctrl+Space：光标后面是空的时候就列全部。</summary>
    private void ShowCompletion()
    {
        if (Editor?.Document == null) return;
        var (word, start, _) = CurrentWord();
        if (word.Length > 0) { ShowWordCompletion(); return; }
        OpenCompletion(LuaApi.Globals.Select(s => new LuaCompletionData(s, 1)).ToList(), start);
    }

    private void OpenCompletion(List<LuaCompletionData> items, int start)
    {
        if (items.Count == 0) return;
        _completionWindow?.Close();
        var w = new CompletionWindow(Editor.TextArea) { StartOffset = start };
        w.Closed += (_, _) => _completionWindow = null;
        foreach (var c in items) w.CompletionList.CompletionData.Add(c);
        _completionWindow = w;
        w.Show();
    }

    private static bool StartsWith(string name, string prefix)
        => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    // ---------- 键盘快捷键 ----------
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            ShowCompletion();
        }
        else if (e.Key == Key.D && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            ToggleComment();
        }
    }

    private void ToggleComment()
    {
        var doc = Editor.Document;
        var seg = (ICSharpCode.AvalonEdit.Document.ISegment)Editor.TextArea.Selection;
        int caretOff = Editor.TextArea.Caret.Offset;
        int startOff = seg.Length == 0 ? caretOff : seg.Offset;
        int endOff = seg.Length == 0 ? caretOff : seg.EndOffset;
        int start = doc.GetLineByOffset(startOff).LineNumber;
        int end = doc.GetLineByOffset(endOff).LineNumber;
        bool hasComment = false;
        for (int i = start; i <= end; i++)
        {
            var l = doc.GetLineByNumber(i);
            var t = doc.GetText(l.Offset, l.Length);
            if (t.TrimStart().StartsWith("--")) { hasComment = true; break; }
        }
        Editor.Document.BeginUpdate();
        for (int i = start; i <= end; i++)
        {
            var l = doc.GetLineByNumber(i);
            var t = doc.GetText(l.Offset, l.Length);
            if (hasComment)
            {
                int idx = t.IndexOf("--", StringComparison.Ordinal);
                if (idx >= 0) doc.Remove(l.Offset + idx, 2);
            }
            else
            {
                doc.Insert(l.Offset, "-- ");
            }
        }
        Editor.Document.EndUpdate();
    }

    private void OnPreviewMouseWheel(object? sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            Editor.FontSize = Math.Max(9, Math.Min(32, Editor.FontSize + (e.Delta > 0 ? 1 : -1)));
        }
    }

    // ---------- 点击变量显示名称 + 值 ----------
    private void UpdateSelectedVariable()
    {
        if (_vm?.Variables == null) return;
        var doc = Editor.Document;
        int off = Editor.TextArea.Caret.Offset;
        if (off < 0 || off > doc.TextLength) { _vm.SelectedVariable = null; return; }
        int s = off, en = off;
        while (s > 0 && IsIdent(doc.GetCharAt(s - 1))) s--;
        while (en < doc.TextLength && IsIdent(doc.GetCharAt(en))) en++;
        if (s == en) { _vm.SelectedVariable = null; return; }
        string word = doc.GetText(s, en - s);
        _vm.SelectedVariable = _vm.Variables.FirstOrDefault(v => v.Name == word);
    }

    private static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '_';

    // ---------- Lua 语法高亮 ----------
    private static IHighlightingDefinition? LoadLuaHighlighting()
    {
        try
        {
            const string xshd = @"<?xml version=""1.0""?>
<SyntaxDefinition name=""Lua"" xmlns=""http://icsharpcode.net/sharpdevelop/syntaxdefinition"">
  <Color name=""Comment"" foreground=""#6A9955"" />
  <Color name=""String"" foreground=""#CE9178"" />
  <Color name=""Number"" foreground=""#B5CEA8"" />
  <Color name=""Keyword"" foreground=""#569CD6"" fontWeight=""bold"" />
  <Color name=""Builtin"" foreground=""#4EC9B0"" />
  <RuleSet>
    <Span name=""Comment"" color=""Comment"" begin=""--\[\["" end=""\]\]"" />
    <Span name=""Comment"" color=""Comment"" begin=""--"" end=""\n"" />
    <Span name=""String"" color=""String"" begin=""'"" end=""'"" />
    <Span name=""String"" color=""String"" begin=""&quot;"" end=""&quot;"" />
    <Span name=""String"" color=""String"" begin=""\[\["" end=""\]\]"" />
    <Rule foreground=""Number"">\b\d+(\.\d+)?\b</Rule>
    <Keywords color=""Keyword"">
      <Word>and</Word><Word>break</Word><Word>do</Word><Word>else</Word>
      <Word>elseif</Word><Word>end</Word><Word>false</Word><Word>for</Word>
      <Word>function</Word><Word>goto</Word><Word>if</Word><Word>in</Word>
      <Word>local</Word><Word>nil</Word><Word>not</Word><Word>or</Word>
      <Word>repeat</Word><Word>return</Word><Word>then</Word><Word>true</Word>
      <Word>until</Word><Word>while</Word>
    </Keywords>
    <Keywords color=""Builtin"">
      <Word>print</Word><Word>log</Word><Word>sleep</Word>
      <Word>vision</Word><Word>plc</Word>
      <Word>string</Word><Word>table</Word><Word>math</Word><Word>os</Word>
      <Word>ipairs</Word><Word>pairs</Word><Word>tonumber</Word><Word>tostring</Word>
      <Word>type</Word><Word>assert</Word><Word>error</Word><Word>pcall</Word>
      <Word>require</Word><Word>select</Word><Word>next</Word><Word>unpack</Word>
      <Word>rawget</Word><Word>rawset</Word><Word>setmetatable</Word><Word>getmetatable</Word>
    </Keywords>
  </RuleSet>
</SyntaxDefinition>";
            using var reader = XmlReader.Create(new StringReader(xshd));
            return HighlightingLoader.Load(reader, HighlightingManager.Instance);
        }
        catch
        {
            return null;
        }
    }

    // ---------- 断点槽（左侧边栏） ----------
    private sealed class BreakpointMargin : AbstractMargin
    {
        private readonly ScriptFlowView _owner;
        public BreakpointMargin(ScriptFlowView owner) { _owner = owner; Width = 18; }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            var vm = _owner._vm;
            if (vm == null || TextView == null) return;
            foreach (int line in vm.Breakpoints)
            {
                if (line < 1 || line > TextView.Document.LineCount) continue;
                double y = TextView.GetVisualTopByDocumentLine(line) + TextView.DefaultLineHeight / 2;
                drawingContext.DrawEllipse(Brushes.Crimson, new Pen(Brushes.White, 1.2), new Point(9, y), 6, 6);
            }
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            var vm = _owner._vm;
            if (vm == null || TextView == null) return;
            e.Handled = true;
            int line = TextView.GetDocumentLineByVisualTop(e.GetPosition(this).Y)?.LineNumber ?? 0;
            if (line > 0) vm.ToggleBreakpointCmd.Execute(line);
        }
    }

    // ---------- 当前执行行高亮 ----------
    private sealed class CurrentLineBackgroundRenderer : IBackgroundRenderer
    {
        private readonly ScriptFlowView _owner;
        public CurrentLineBackgroundRenderer(ScriptFlowView owner) { _owner = owner; }
        public KnownLayer Layer => KnownLayer.Background;
        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            var vm = _owner._vm;
            if (vm == null || vm.CurrentLine < 1 || vm.CurrentLine > textView.Document.LineCount) return;
            double y = textView.GetVisualTopByDocumentLine(vm.CurrentLine);
            var brush = new SolidColorBrush(Color.FromArgb(46, 37, 99, 235));
            drawingContext.DrawRectangle(brush, null, new Rect(0, y, textView.ActualWidth, textView.DefaultLineHeight));
        }
    }

    // ---------- 每行最右侧的耗时毫秒 ----------
    private sealed class LineCostBackgroundRenderer : IBackgroundRenderer
    {
        private readonly ScriptFlowView _owner;
        public LineCostBackgroundRenderer(ScriptFlowView owner) { _owner = owner; }
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            var vm = _owner._vm;
            if (vm == null || textView.Document == null || vm.LineMs.Count == 0) return;

            // 字号取编辑器本身的（TextView 不直接暴露字体）
            double fs = _owner.Editor != null ? _owner.Editor.FontSize : 13;
            var ff = _owner.Editor != null ? _owner.Editor.FontFamily : new FontFamily("Consolas");
            var typeface = new Typeface(ff, FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);
            var fg = new SolidColorBrush(Color.FromRgb(122, 122, 128));
            var bg = new SolidColorBrush(Color.FromArgb(226, 245, 245, 247));
            double lineH = textView.DefaultLineHeight;
            double dpi = VisualTreeHelper.GetDpi(textView).PixelsPerDip;
            double right = textView.ActualWidth - 8;

            foreach (var kv in vm.LineMs)
            {
                int lineNo = kv.Key;
                if (lineNo < 1 || lineNo > textView.Document.LineCount) continue;
                double y = textView.GetVisualTopByDocumentLine(lineNo);
                if (y < -lineH || y > textView.ActualHeight) continue;   // 只画看得见的行

                int hits = vm.LineHits.TryGetValue(lineNo, out var n) ? n : 1;
                var txt = kv.Value.ToString("F1") + "ms" + (hits > 1 ? " ×" + hits : "");
                var ft = new FormattedText(txt, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    typeface, Math.Max(10, fs - 1), fg, dpi);
                double x = right - ft.Width;
                drawingContext.DrawRoundedRectangle(bg, null, new Rect(x - 5, y + 1, ft.Width + 10, lineH - 2), 4, 4);
                drawingContext.DrawText(ft, new Point(x, y + (lineH - ft.Height) / 2));
            }
        }
    }
}
// 温启志：18719361399  混淆: 温t启y志c：q1i8i7f1a9g3m6n1t3f9s9
