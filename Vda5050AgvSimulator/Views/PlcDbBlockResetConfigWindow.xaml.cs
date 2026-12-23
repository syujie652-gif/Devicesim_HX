#nullable disable

using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Vda5050AgvSimulator.Helpers;
using Vda5050AgvSimulator.Models.Plc;
using Vda5050AgvSimulator.Services.Plc;

namespace Vda5050AgvSimulator.Views;

/// <summary>
/// 全局PLC复位配置窗口。
/// 所有PLC、所有DB块共用同一份复位模板。
///
/// 说明：
/// 1. 界面由独立XAML构建，使用本地样式，不引用外部命名资源。
/// 2. 数据先编辑副本，点击确定后再写回全局复位模板。
/// 3. 复位地址支持 5.0、DB{DB}.5.0、DB*.5.0、DB1500.5.0，最终执行时按当前目标DB块号解析。
/// </summary>
public partial class PlcDbBlockResetConfigWindow : Window, INotifyPropertyChanged
{
    /// <summary>
    /// 仅用于显示地址解析示例，并兼容旧调用方式；复位配置不再属于该DB块。
    /// </summary>
    private readonly PlcDbBlockModel _contextDbBlock;

    public int DbNumber => _contextDbBlock?.DbNumber ?? 0;

    public ObservableCollection<PlcDbBlockResetItemModel> ResetItems { get; } = [];

    public PlcDbBlockResetItemModel SelectedResetItem
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler PropertyChanged;

    public PlcDbBlockResetConfigWindow()
        : this(null)
    {
    }

    /// <summary>
    /// 兼容原来传入选中DB块的调用方式。
    /// dbBlock 现在只作为地址解析示例上下文，不再作为复位配置的存储对象。
    /// </summary>
    public PlcDbBlockResetConfigWindow(PlcDbBlockModel dbBlock)
    {
        _contextDbBlock = dbBlock;

        InitializeComponent();
        ProtocolView = new ListCollectionView(SharedProtocolItems) { Filter = MatchesProtocol };
        ResetItems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ResetStatus));
        DataContext = this;
        LoadFromTarget();
        LoadSharedProtocol();
    }

    public sealed class SharedProtocolChoice
    {
        public string SignalName { get; set; }
        public string Address { get; set; }
        public string Remark { get; set; }
    }

    public ObservableCollection<SharedProtocolChoice> SharedProtocolItems { get; } = [];
    public ICollectionView ProtocolView { get; }
    private string _protocolSearchText = string.Empty;
    private string _protocolLoadError = string.Empty;
    private string _importStatus = string.Empty;

    public string ProtocolSearchText
    {
        get => _protocolSearchText;
        set
        {
            value = value ?? string.Empty;
            if (_protocolSearchText == value) return;
            _protocolSearchText = value;
            OnPropertyChanged();
            ProtocolView?.Refresh();
            NotifyProtocolSelection();
        }
    }

    public string AddressHint => DbNumber > 0
        ? $"地址示例：2.0 → DB{DbNumber}.2.0；导入采用相对偏移，兼容原有 DB{{DB}}、DB* 和固定DB地址格式。"
        : "地址示例：2.0 → 当前DB的2.0；导入采用相对偏移，兼容原有DB地址格式。";

    public bool HasSelectedProtocol => (ProtocolGrid?.SelectedItems.Count ?? 0) > 0;

    public string ProtocolStatus => string.IsNullOrEmpty(_protocolLoadError)
        ? $"显示 {ProtocolView?.Cast<object>().Count() ?? 0} / {SharedProtocolItems.Count} 项 · 已选 {ProtocolGrid?.SelectedItems.Count ?? 0} 项"
        : _protocolLoadError;

    public string ResetStatus => $"共 {ResetItems.Count} 项 · 已选 {ResetGrid?.SelectedItems.Count ?? 0} 项" +
                                 (string.IsNullOrEmpty(_importStatus) ? string.Empty : " · " + _importStatus);

    private bool MatchesProtocol(object value)
    {
        if (value is not SharedProtocolChoice item) return false;
        var keyword = ProtocolSearchText.Trim();
        return keyword.Length == 0 || new[] { item.SignalName, item.Address, item.Remark }
            .Any(x => (x ?? string.Empty).IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    // 使用现有共享基础协议解析入口；空本地协议清单避免混入当前DB的自定义覆盖项。
    private void LoadSharedProtocol()
    {
        _protocolLoadError = string.Empty;
        try
        {
            var sharedContext = new PlcDbBlockModel
            {
                DbNumber = DbNumber > 0 ? DbNumber : 1500,
                ProtocolItems = []
            };
            var choices = new List<SharedProtocolChoice>();
            foreach (var item in PlcProtocolTemplate.Basic.GetEffectiveItems(sharedContext))
            {
                if (item == null || !string.Equals(item.DataType?.Trim(), "Bool", StringComparison.OrdinalIgnoreCase))
                    continue;
                var address = GetRelativeBoolAddress(item.OffsetAddress);
                if (address == null) continue;
                choices.Add(new SharedProtocolChoice
                {
                    SignalName = item.SignalName ?? string.Empty,
                    Address = address,
                    Remark = item.Remark ?? string.Empty
                });
            }

            SharedProtocolItems.Clear();
            foreach (var item in choices) SharedProtocolItems.Add(item);
        }
        catch (Exception ex)
        {
            _protocolLoadError = "共享协议读取失败：" + ex.Message;
        }

        ProtocolView.Refresh();
        NotifyProtocolSelection();
    }

    private string GetRelativeBoolAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var service = PlcDbBlockService.Instance;
        address = address.Trim();
        if (!service.IsBoolDbAddressOrTemplate(address)) return null;
        var db = DbNumber > 0 ? DbNumber : 1500;
        if (service.TryParseDbAddressOrTemplate(address, db, out _, out var offset, out var bit))
            return $"{offset}.{bit}";
        return null;
    }

    private void NotifyProtocolSelection()
    {
        OnPropertyChanged(nameof(ProtocolStatus));
        OnPropertyChanged(nameof(HasSelectedProtocol));
    }

    private void ProtocolGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => NotifyProtocolSelection();

    private void ResetGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(ResetStatus));

    private void ClearProtocolSearch_Click(object sender, RoutedEventArgs e) => ProtocolSearchText = string.Empty;
    private void RefreshProtocol_Click(object sender, RoutedEventArgs e) => LoadSharedProtocol();
    private void SelectAllProtocol_Click(object sender, RoutedEventArgs e) => ProtocolGrid.SelectAll();
    private void UnselectAllProtocol_Click(object sender, RoutedEventArgs e) => ProtocolGrid.UnselectAll();
    private void SelectAllReset_Click(object sender, RoutedEventArgs e) => ResetGrid.SelectAll();
    private void EnableSelectedReset_Click(object sender, RoutedEventArgs e) => SetSelectedResetEnabled(true);
    private void DisableSelectedReset_Click(object sender, RoutedEventArgs e) => SetSelectedResetEnabled(false);

    private bool CommitResetEdits()
    {
        return ResetGrid.CommitEdit(DataGridEditingUnit.Cell, true) &&
               ResetGrid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private void SetSelectedResetEnabled(bool enabled)
    {
        if (!CommitResetEdits()) return;
        var selected = ResetGrid.SelectedItems.OfType<PlcDbBlockResetItemModel>().ToList();
        foreach (var item in selected) item.IsEnabled = enabled;
        ResetGrid.Items.Refresh();
        foreach (var item in selected)
            if (!ResetGrid.SelectedItems.Contains(item))
                ResetGrid.SelectedItems.Add(item);
    }

    private void ImportSelectedProtocol_Click(object sender, RoutedEventArgs e)
    {
        if (!CommitResetEdits()) return;
        var selected = ProtocolGrid.SelectedItems.OfType<SharedProtocolChoice>().ToList();
        var existing = new HashSet<string>(ResetItems.Where(x => x != null)
                .Select(x => GetRelativeBoolAddress(x.ResetAddress)).Where(x => x != null),
            StringComparer.OrdinalIgnoreCase);
        var added = 0;
        var skipped = 0;
        PlcDbBlockResetItemModel last = null;
        foreach (var item in selected)
        {
            if (!existing.Add(item.Address))
            {
                skipped++;
                continue;
            }

            var nextId = GetNextResetItemId();
            last = new PlcDbBlockResetItemModel
            {
                ResetItemId = nextId,
                ResetName = string.IsNullOrWhiteSpace(item.SignalName) ? $"复位项-{nextId}" : item.SignalName,
                ResetAddress = item.Address,
                IsEnabled = true,
                ResetValue = false,
                Remark = item.Remark
            };
            ResetItems.Add(last);
            added++;
        }

        if (last != null)
        {
            ResetGrid.UnselectAll();
            SelectedResetItem = last;
            ResetGrid.ScrollIntoView(last);
        }

        _importStatus = $"导入 {added} 项，跳过重复地址 {skipped} 项";
        OnPropertyChanged(nameof(ResetStatus));
    }

    private void LoadFromTarget()
    {
        ResetItems.Clear();

        foreach (var resetItem in PlcStoreService.Instance.GetGlobalResetItemsSnapshot())
        {
            if (resetItem == null)
            {
                continue;
            }

            ResetItems.Add(resetItem.Clone());
        }

        NormalizeResetItems();

        SelectedResetItem = ResetItems.FirstOrDefault();
    }

    private void AddResetItemButton_Click(object sender, RoutedEventArgs e)
    {
        var nextId = GetNextResetItemId();

        var resetItem = new PlcDbBlockResetItemModel
        {
            ResetItemId = nextId,
            ResetName = $"复位项-{nextId}",
            IsEnabled = true,
            ResetAddress = "0.0",
            ResetValue = false,
            Remark = string.Empty
        };

        ResetItems.Add(resetItem);

        SelectedResetItem = resetItem;
    }

    private void RemoveResetItemButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CommitResetEdits()) return;
        var selected = ResetGrid.SelectedItems.OfType<PlcDbBlockResetItemModel>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "请先选择要删除的复位项。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show(this, $"确定删除选中的 {selected.Count} 项复位配置吗？", "删除复位项",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var index = ResetItems.IndexOf(selected[0]);
        foreach (var item in selected) ResetItems.Remove(item);
        SelectedResetItem =
            ResetItems.Count == 0 ? null : ResetItems[Math.Max(0, Math.Min(index, ResetItems.Count - 1))];
    }

    private void ClearResetItemsButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResetItems.Count == 0)
        {
            return;
        }

        var result = MessageBox.Show(
            "确定清空全局PLC复位模板吗？\r\n清空后点击“复位当前DB”会按整块清零逻辑执行。",
            "清空全局复位配置",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        ResetItems.Clear();

        SelectedResetItem = null;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CommitResetEdits() || !ValidateResetItems())
        {
            return;
        }

        NormalizeResetItems();

        var normalizedItems = ResetItems
            .Where(x => x != null)
            .OrderBy(x => x.ResetItemId)
            .Select(x => x.Clone())
            .ToList();

        try
        {
            PlcStoreService.Instance.ReplaceGlobalResetItems(normalizedItems);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存全局复位配置失败：\r\n" + ex.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // 兼容旧配置窗口的保存流程：同步当前上下文DB块，真正运行时仍只读取全局模板。
        if (_contextDbBlock != null)
        {
            _contextDbBlock.ResetItems ??= [];
            _contextDbBlock.ResetItems.Clear();

            foreach (var resetItem in normalizedItems)
            {
                _contextDbBlock.ResetItems.Add(resetItem.Clone());
            }
        }

        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private bool ValidateResetItems()
    {
        var duplicateId = ResetItems
            .Where(x => x != null)
            .Where(x => x.ResetItemId > 0)
            .GroupBy(x => x.ResetItemId)
            .FirstOrDefault(x => x.Count() > 1);

        if (duplicateId != null)
        {
            MessageBox.Show(
                $"复位项ID重复：{duplicateId.Key}",
                "提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        foreach (var resetItem in ResetItems.Where(x => x != null))
        {
            if (resetItem.ResetItemId <= 0)
            {
                resetItem.ResetItemId = GetNextResetItemId();
            }

            if (string.IsNullOrWhiteSpace(resetItem.ResetName))
            {
                resetItem.ResetName = $"复位项-{resetItem.ResetItemId}";
            }

            resetItem.ResetAddress = resetItem.ResetAddress?.Trim() ?? string.Empty;
            resetItem.Remark ??= string.Empty;

            if (!resetItem.IsEnabled)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(resetItem.ResetAddress))
            {
                MessageBox.Show(
                    $"启用的复位项地址不能为空：{resetItem.ResetName}",
                    "提示",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return false;
            }

            if (!PlcDbBlockService.Instance.IsBoolDbAddressOrTemplate(resetItem.ResetAddress))
            {
                MessageBox.Show(
                    $"复位项地址必须是Bool地址，例如 5.0，也兼容 DB{{DB}}.5.0、DB*.5.0、DB1500.5.0。\r\n复位项={resetItem.ResetName}\r\n当前地址={resetItem.ResetAddress}",
                    "提示",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return false;
            }
        }

        return true;
    }

    private void NormalizeResetItems()
    {
        var usedIds = ResetItems
            .Where(x => x != null)
            .Where(x => x.ResetItemId > 0)
            .GroupBy(x => x.ResetItemId)
            .Where(x => x.Count() == 1)
            .Select(x => x.Key)
            .ToHashSet();

        var nextId = 1;

        foreach (var resetItem in ResetItems.Where(x => x != null).ToList())
        {
            if (resetItem.ResetItemId <= 0 ||
                ResetItems.Count(x => x != null && x.ResetItemId == resetItem.ResetItemId) > 1)
            {
                while (usedIds.Contains(nextId))
                {
                    nextId++;
                }

                resetItem.ResetItemId = nextId;
                usedIds.Add(nextId);
                nextId++;
            }

            if (string.IsNullOrWhiteSpace(resetItem.ResetName))
            {
                resetItem.ResetName = $"复位项-{resetItem.ResetItemId}";
            }

            resetItem.ResetAddress = resetItem.ResetAddress?.Trim() ?? string.Empty;

            resetItem.Remark ??= string.Empty;
        }
    }

    private int GetNextResetItemId()
    {
        var maxId = ResetItems
            .Where(x => x != null)
            .Select(x => x.ResetItemId)
            .DefaultIfEmpty(0)
            .Max();

        return maxId + 1;
    }

    private void OnPropertyChanged([CallerMemberName] string propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}