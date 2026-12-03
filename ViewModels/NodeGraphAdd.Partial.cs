using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace NoCodeVision.ViewModels;

/// <summary>
/// 节点图「按按钮添加」的补充部分：和普通流程一样点「➕ 添加」选算子，
/// 不用再从左边功能库拖到画布。
/// </summary>
public partial class NodeGraphViewModel
{
    private bool _isAddMenuOpen;

    /// <summary>添加菜单开没开（绑到 Popup 上）。</summary>
    public bool IsAddMenuOpen { get => _isAddMenuOpen; set => SetField(ref _isAddMenuOpen, value); }

    private ICommand? _toggleAddMenuCmd;
    private ICommand? _addNodeCmd;
    private ICommand? _deleteSelectedCmd;
    private ICommand? _clearCmd;

    public ICommand ToggleAddMenuCmd =>
        _toggleAddMenuCmd ??= new RelayCommand(_ => IsAddMenuOpen = !IsAddMenuOpen);

    /// <summary>菜单里点一个算子就在画布空位加一个节点（参数可以是 ToolItem 或算子名）。</summary>
    public ICommand AddNodeCmd => _addNodeCmd ??= new RelayCommand(o =>
    {
        var name = o is ToolItem t ? t.Name : o as string;
        AddNode(name);
        // 加完不收起菜单：现场经常要连着加好几个算子
        IsAddMenuOpen = true;
    });

    public ICommand DeleteSelectedCmd => _deleteSelectedCmd ??= new RelayCommand(_ =>
    {
        foreach (var n in SelectedNodes.ToList()) DeleteNode(n);
    }, _ => SelectedNodes.Count > 0);

    public ICommand ClearCmd => _clearCmd ??= new RelayCommand(_ =>
    {
        Nodes.Clear();
        Links.Clear();
        SelectedNodes.Clear();
        SelectedNode = null;
        if (_flow != null)
        {
            _flow.Steps.Clear();
            Owner.SelectedStep = null;
        }
    });

    /// <summary>加一个节点：先找画布上靠左上的空位，再按算子名建步骤。</summary>
    public void AddNode(string? toolName)
    {
        if (_flow == null || string.IsNullOrWhiteSpace(toolName)) return;
        var name = toolName.Trim();
        var at = NextFreeSpot();

        // 拖拽用的功能库里有这个名字，就沿用原来的建法
        if (Palette.SelectMany(c => c.Tools).Any(t => t.Name == name))
        {
            AddNodeAt(name, at);
            return;
        }

        // 功能库里没有（比如「拍张照片」「动轴」这类），按步骤类型表兜底
        var (icon, type) = FlowViewModel.ToolToIconType(name);
        var step = new VisionFlowStep
        {
            Index = _flow.Steps.Count + 1,
            Function = name,
            Name = name,
            Icon = icon,
            StepType = type,
            ParamSummary = "-",
            NodeX = at.X,
            NodeY = at.Y,
        };
        _flow.Steps.Add(step);
        var node = new NodeGraphNode(this, step);
        Nodes.Add(node);
        _syncing = true;
        try
        {
            SelectedNodes.Clear();
            SelectedNodes.Add(node);
        }
        finally { _syncing = false; }
        SelectedNode = node;
        Owner.SelectedStep = node.Step;
    }

    /// <summary>从左到右、从上到下找一个不和已有节点重叠的位置。</summary>
    private Point NextFreeSpot()
    {
        double x = 60, y = 60;
        for (int i = 0; i < 400; i++)
        {
            bool taken = Nodes.Any(n => Math.Abs(n.Step.NodeX - x) < 40 && Math.Abs(n.Step.NodeY - y) < 40);
            if (!taken) return new Point(x, y);
            x += 250;
            if (x > 1100) { x = 60; y += 130; }
        }
        return new Point(x, y);
    }
}
