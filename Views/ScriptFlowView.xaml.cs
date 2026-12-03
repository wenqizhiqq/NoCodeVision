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
    private readonly LineCostMargin _costMargin;

    public ScriptFlowView()
    {
        InitializeComponent();
        _costMargin = new LineCostMargin(this);
        _bpMargin = new BreakpointMargin(this);
        Editor.TextArea.LeftMargins.Insert(0, _costMargin);   // 每行耗时（最左）
        Editor.TextArea.LeftMargins.Insert(1, _bpMargin);     // 断点圆点
        Editor.TextArea.TextView.BackgroundRenderers.Add(new CurrentLineBackgroundRenderer(this));
        Editor.SyntaxHighlighting = LoadLuaHighlighting();
        Editor.Options.ConvertTabsToSpaces = true;
        Editor.Options.IndentationSize = 4;
        Editor.Options.EnableRectangularSelection = true;
        Editor.Options.AllowScrollBelowDocument = true;
        Editor.Options.HighlightCurrentLine = false;   // 当前行由 CurrentLineBackgroundRenderer 画

        // 从 NoCodeMotion 移植过来的编辑器能力：语义着色 + 自动缩进
        Editor.TextArea.TextView.LineTransformers.Add(new LuaSemanticColorizer());
        Editor.TextArea.IndentationStrategy = new LuaIndentationStrategy();

        Editor.TextChanged += (_, _) =>
        {
            if (_vm?.SelectedFlow != null) _vm.SelectedFlow.ScriptContent = Editor.Text;
        };
        Editor.TextArea.Caret.PositionChanged += (_, _) => UpdateSelectedVariable();
        Editor.TextArea.PreviewMouseLeftButtonUp += OnEditorMouseUp;
        Editor.TextArea.TextView.MouseHover += OnTextViewMouseHover;
        Editor.TextArea.TextView.MouseHoverStopped += (_, _) => VarPopup.IsOpen = false;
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
            _costMargin.InvalidateVisual();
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
        if (e.Text == "(")
        {
            ShowSignature();
            return;
        }
        if (e.Text == ")")
        {
            SigPopup.IsOpen = false;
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
        else if (e.Key == Key.F5)
        {
            e.Handled = true;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) _vm?.StopScriptCmd.Execute(null);
            else _vm?.RunScriptCmd.Execute(null);
        }
        else if (e.Key == Key.F10)
        {
            e.Handled = true;
            _vm?.StepScriptCmd.Execute(null);
        }
        else if (e.Key == Key.F11)
        {
            e.Handled = true;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) _vm?.StepOutScriptCmd.Execute(null);
            else _vm?.StepIntoScriptCmd.Execute(null);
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

    /// <summary>鼠标点一下变量：在鼠标旁边弹个小窗，显示它现在的值。</summary>
    private void OnEditorMouseUp(object? sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateSelectedVariable();
            ShowVariablePopup();
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void ShowVariablePopup() => ShowVariablePopupAt(Editor.TextArea.Caret.Offset);

    private void ShowVariablePopupAt(int off)
    {
        if (VarPopup == null) return;
        var doc = Editor.Document;
        if (off < 0 || off > doc.TextLength) { VarPopup.IsOpen = false; return; }
        int s = off, en = off;
        while (s > 0 && IsIdent(doc.GetCharAt(s - 1))) s--;
        while (en < doc.TextLength && IsIdent(doc.GetCharAt(en))) en++;
        if (s == en) { VarPopup.IsOpen = false; return; }
        string word = doc.GetText(s, en - s);

        string value, meta;
        var rt = _vm?.Variables.FirstOrDefault(v => v.Name == word);
        if (rt != null)
        {
            value = string.IsNullOrEmpty(rt.Value) ? "（还没值）" : rt.Value;
            meta = ((rt.Scope ?? "") + (string.IsNullOrEmpty(rt.Type) ? "" : " · " + rt.Type)).Trim(' ', '·');
        }
        else
        {
            var g = VariablesViewModel.Instance?.Variables.FirstOrDefault(x => x.Name == word);
            if (g != null)
            {
                value = string.IsNullOrEmpty(g.Value) ? "（还没值）" : g.Value;
                meta = "变量页 · " + g.Type;
            }
            else
            {
                var api = NoCodeVision.Editing.LuaApi.Find(word);
                if (api == null) { VarPopup.IsOpen = false; return; }
                value = api.Signature;
                meta = "能直接调用";
            }
        }

        TxtVarName.Text = word;
        TxtVarMeta.Text = meta;
        TxtVarValue.Text = value;
        VarPopup.IsOpen = true;
    }

    /// <summary>鼠标停在变量上：不点也能看到它现在的值。</summary>
    private void OnTextViewMouseHover(object? sender, MouseEventArgs e)
    {
        var pos = Editor.GetPositionFromPoint(e.GetPosition(Editor.TextArea.TextView));
        if (pos == null) { VarPopup.IsOpen = false; return; }
        int off;
        try { off = Editor.Document.GetOffset(pos.Value.Line, pos.Value.Column); }
        catch { VarPopup.IsOpen = false; return; }
        ShowVariablePopupAt(off);
    }

    /// <summary>输入左括号时，把当前函数的签名显示在光标下面。</summary>
    private void ShowSignature()
    {
        if (SigPopup == null) return;
        var doc = Editor.Document;
        int off = Editor.TextArea.Caret.Offset - 2;   // 跳过刚输入的 "("
        if (off < 0) return;

        int end = off + 1;
        int s = off + 1;
        while (s > 0 && IsIdent(doc.GetCharAt(s - 1))) s--;
        if (s == end) { SigPopup.IsOpen = false; return; }
        string word = doc.GetText(s, end - s);

        string module = "";
        if (s > 1 && doc.GetCharAt(s - 1) == '.')
        {
            int s2 = s - 1;
            while (s2 > 0 && IsIdent(doc.GetCharAt(s2 - 1))) s2--;
            module = doc.GetText(s2, s - 1 - s2);
        }

        var sym = module.Length > 0 ? NoCodeVision.Editing.LuaApi.FindMember(module, word)
                                    : NoCodeVision.Editing.LuaApi.Find(word);
        if (sym == null || string.IsNullOrWhiteSpace(sym.Signature)) { SigPopup.IsOpen = false; return; }

        TxtSignature.Text = sym.Signature;
        TxtSignatureDesc.Text = sym.Description;
        SigPopup.HorizontalOffset = Editor.TextArea.Caret.Column * -1;
        SigPopup.IsOpen = true;
    }

    private static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '_';

    // ---------- Lua 语法高亮（配色跟 NoCodeMotion 一致） ----------
    private static IHighlightingDefinition? LoadLuaHighlighting()
    {
        try
        {
            const string xshd = @"<?xml version=""1.0""?>
<SyntaxDefinition name=""Lua"" extensions="".lua"" xmlns=""http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008"">
  <Color name=""Comment""  foreground=""#6A9955"" />
  <Color name=""String""   foreground=""#A31515"" />
  <Color name=""Number""   foreground=""#098658"" />
  <Color name=""Keyword""  foreground=""#AF00DB"" />
  <Color name=""Function"" foreground=""#795E26"" />
  <Color name=""StdLib""   foreground=""#1F7A8C"" />
  <Color name=""Operator"" foreground=""#5A6C7D"" />
  <RuleSet>
    <Span color=""Comment"" begin=""--\[\["" end=""\]\]"" />
    <Span color=""Comment"" begin=""--"" />
    <Span color=""String"" begin=""&quot;"" end=""&quot;"" />
    <Span color=""String"" begin=""'"" end=""'"" />
    <Span color=""String"" begin=""\[\["" end=""\]\]"" />
    <Rule color=""Number"">\b\d+(\.\d+)?\b</Rule>
    <Keywords color=""Keyword"">
      <Word>and</Word><Word>break</Word><Word>do</Word><Word>else</Word>
      <Word>elseif</Word><Word>end</Word><Word>false</Word><Word>for</Word>
      <Word>function</Word><Word>goto</Word><Word>if</Word><Word>in</Word>
      <Word>local</Word><Word>nil</Word><Word>not</Word><Word>or</Word>
      <Word>repeat</Word><Word>return</Word><Word>then</Word><Word>true</Word>
      <Word>until</Word><Word>while</Word>
    </Keywords>
    <Rule color=""Function"">\b(print|log|sleep)\b</Rule>
    <Keywords color=""StdLib"">
      <Word>vision</Word><Word>plc</Word><Word>string</Word><Word>table</Word><Word>math</Word><Word>os</Word>
    </Keywords>
    <Rule color=""Function"">(?&lt;=\.)\w+</Rule>
    <Rule color=""Operator"">[+\-*/%^#=~&lt;&gt;(){}\[\];:,.]+</Rule>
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

    // ---------- 每行耗时（编辑器最左侧边栏，和 NoCodeMotion 一样） ----------
    private sealed class LineCostMargin : AbstractMargin
    {
        private readonly ScriptFlowView _owner;
        public LineCostMargin(ScriptFlowView owner) { _owner = owner; Width = 64; }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            var vm = _owner._vm;
            var tv = TextView;
            if (vm == null || tv?.Document == null) return;

            var editor = _owner.Editor;
            var typeface = new Typeface(editor?.FontFamily ?? new FontFamily("Consolas"),
                FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);
            var fg = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93));
            double lineH = tv.DefaultLineHeight;
            double dpi = VisualTreeHelper.GetDpi(tv).PixelsPerDip;

            for (int i = 1; i <= tv.Document.LineCount; i++)
            {
                if (!vm.LineMs.TryGetValue(i, out var ms)) continue;
                double y = tv.GetVisualTopByDocumentLine(i);
                if (y < -lineH || y > tv.ActualHeight) continue;   // 只画看得见的行

                int hits = vm.LineHits.TryGetValue(i, out var n) ? n : 1;
                string text = ms.ToString("F1") + "ms" + (hits > 1 ? " ×" + hits : "");
                var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    typeface, 10, fg, dpi);
                if (ft.Width > Width - 6)
                {
                    text = ms.ToString("F0") + "ms";
                    ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        typeface, 10, fg, dpi);
                }
                drawingContext.DrawText(ft, new Point(Width - ft.Width - 4, y + (lineH - ft.Height) / 2));
            }
        }
    }

}
// 温启志：18719361399  混淆: 温t启y志c：q1i8i7f1a9g3m6n1t3f9s9
