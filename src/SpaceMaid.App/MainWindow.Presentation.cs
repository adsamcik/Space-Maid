using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using SpaceMaid.Core.Analysis;
using SpaceMaid.Core.Scanning;

namespace SpaceMaid.App;

public partial class MainWindow
{
    private sealed record ExplorerPresentation(ScanSnapshot Scan, bool PreferLogicalSize, ScanEntry Selected, bool Expanded,
        ScanEntry Folder, int ChildCount, IReadOnlyList<SpaceContribution> Contributions);

    private static int[] PreparedChildOrder(ScanSnapshot scan, int directory, Dictionary<int, int[]> orders,
        ScanSortColumn column, bool descending, bool useAllocation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (orders.TryGetValue(directory, out var cached)) return cached;
        return orders[directory] = SortExplorerChildren(scan, directory, column, descending, useAllocation, token);
    }

    private static ExplorerPresentation PrepareEntry(ScanSnapshot scan, ExplorerRows explorer, int link,
        IReadOnlyDictionary<int, SpaceKind> kinds, Dictionary<int, int[]> childOrders, Dictionary<int, int[]> mapOrders,
        ScanSortColumn column, bool descending, CancellationToken token, int? mapFolder = null)
    {
        var selected = scan.Entry(link);
        var folder = mapFolder is { } folderLink ? scan.Entry(folderLink)
            : selected.IsDirectory && selected.IsPrimaryName && (selected.ParentIndex < 0 || explorer.RemovalFor(link) is null) ? selected : scan.Entry(scan.PrimaryLink(selected.ParentIndex));
        bool useAllocation = explorer.UseAllocation;
        PreparedChildOrder(scan, folder.FileIndex, childOrders, column, descending, useAllocation, token);
        var children = MapOrder(folder.FileIndex);
        long total = folder.AttributedBytes(useAllocation);
        var contributions = TreemapLayout.ContributionsForBasis(scan, folder.FileIndex, children, kinds, useAllocation);
        if (contributions.Count > 32 && contributions.Any(part => TreemapLayout.CanNest(scan, part, total)))
            contributions = TreemapLayout.ContributionsForBasis(scan, folder.FileIndex, children, kinds, useAllocation, maximum: 32);
        var nestedOrders = new Dictionary<int, int[]>();
        foreach (var part in contributions.Where(part => TreemapLayout.CanNest(scan, part, total)))
        {
            int directory = scan.Entry(part.Link).FileIndex;
            PreparedChildOrder(scan, directory, childOrders, column, descending, useAllocation, token);
            nestedOrders[directory] = MapOrder(directory);
        }
        contributions = TreemapLayout.NestForBasis(scan, contributions, nestedOrders, kinds, useAllocation);
        token.ThrowIfCancellationRequested();
        return new(scan, explorer.PreferLogicalSize, selected, explorer.IsExpanded(link), folder, children.Length, contributions);

        int[] MapOrder(int directory)
        {
            token.ThrowIfCancellationRequested();
            if (mapOrders.TryGetValue(directory, out var cached)) return cached;
            return mapOrders[directory] = descending && (column is ScanSortColumn.Share or ScanSortColumn.Allocated)
                && childOrders.TryGetValue(directory, out var treeOrder)
                ? treeOrder : scan.SortedChildrenByBasis(directory, ScanSortColumn.Share, true, useAllocation, token);
        }
    }

    private void PublishEntry(ExplorerPresentation presentation)
    {
        var (scan, preferLogicalSize, selected, expanded, folder, childCount, contributions) = presentation;
        bool useAllocation = scan.HasAllocationData && !preferLogicalSize;
        long total = folder.AttributedBytes(useAllocation);
        EntryDetail.DataContext = new ExplorerRow(scan, selected, 0, expanded) { PreferLogicalSize = preferLogicalSize, Removal = _explorer?.RemovalFor(selected.LinkIndex) };
        EntryDetail.Visibility = Visibility.Visible;
        ShowPath(scan.EntryPath(folder.LinkIndex)!);
        SelectedEntryPath.Visibility = scan.EntryPath(selected.LinkIndex) == _currentPath ? Visibility.Collapsed : Visibility.Visible;
        bool unmeasured = scan.IsUnmeasuredDirectory(folder.FileIndex);
        ClearMap();
        SpaceMap.Weights = contributions.Select(item => item.Bytes).ToArray();
        foreach (var contribution in contributions)
        {
            if (contribution.Children is not { Count: > 0 } nested)
            {
                SpaceMap.Children.Add(CreateMapButton(scan, contribution, folder, total));
                continue;
            }
            var header = CreateMapButton(scan, contribution, folder, total, isHeader: true);
            var nestedMap = new TreemapPanel { Weights = nested.Select(part => part.Bytes).ToArray(), ClipToBounds = true };
            nestedMap.Margin = new(2);
            nestedMap.SetBinding(Panel.BackgroundProperty, new System.Windows.Data.Binding(nameof(Panel.Background)) { Source = SpaceMap });
            var nestedFolder = scan.Entry(contribution.Link);
            foreach (var part in nested) nestedMap.Children.Add(CreateMapButton(scan, part, nestedFolder, contribution.Bytes));
            var grid = new Grid();
            grid.RowDefinitions.Add(new() { Height = new(44) });
            grid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
            grid.Children.Add(header);
            Grid.SetRow(nestedMap, 1);
            grid.Children.Add(nestedMap);
            var region = new Border { Child = grid, Tag = nestedMap, CornerRadius = new(6), BorderThickness = new(2), ClipToBounds = true };
            region.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Button.Background)) { Source = header });
            region.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding(nameof(Button.BorderBrush)) { Source = header });
            SpaceMap.Children.Add(region);
        }
        SpaceMap.InvalidateMeasure();
        MapHint.Text = unmeasured ? "Folder contents were not checked. Use Recheck this folder to measure them."
            : useAllocation ? "No observed allocation in this folder." : "No observed logical bytes in this folder.";
        MapHint.Visibility = contributions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateMapColors();
        UpdateExplorerActions();
    }

    private Button CreateMapButton(ScanSnapshot scan, SpaceContribution contribution, ScanEntry folder, long total, bool isHeader = false)
    {
        string share = total > 0 ? $"{100d * contribution.Bytes / total:0.#}%" : "—";
        bool binStorage = contribution.Link >= 0 && RecycleBinService.RootForFolder(contribution.Path) is not null
            && scan.Entry(contribution.Link).IsDirectory;
        string name = binStorage ? RecycleBinService.StorageName : contribution.Name;
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = name + (isHeader ? " ›" : ""), FontWeight = contribution.Link == -2 ? FontWeights.Normal : FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = SizeText.Format(contribution.Bytes), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, isHeader ? 2 : 4, 0, 0), FontSize = 12 });
        string type = contribution.Link >= 0 && !scan.Entry(contribution.Link).IsDirectory
            ? FileTypeClassifier.DescribeDetails(contribution.Name) : "";
        var button = new Button { Content = text, Tag = text, DataContext = contribution, Style = (Style)FindResource("TreemapTile"), Padding = isHeader ? new(8, 5, 8, 5) : new(10), ToolTip = $"{contribution.Path}\n{SizeText.Format(contribution.Bytes)} · {share} of parent" + (type.Length > 0 ? $"\n{type}" : "") };
        if (binStorage)
        {
            var tip = new TextBlock { MaxWidth = 320, TextWrapping = TextWrapping.Wrap };
            tip.Text = $"{name}\n{button.ToolTip}\n{RecycleBinService.StorageDescription}";
            button.ToolTip = tip;
        }
        if (isHeader)
        {
            // Wide parent bands keep size on the right; compact bands stack it
            // below the name within the parent band.
            var title = new Grid();
            title.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            title.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            title.RowDefinitions.Add(new() { Height = GridLength.Auto });
            title.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var titleName = (TextBlock)text.Children[0];
            var facts = (TextBlock)text.Children[1];
            text.Children.Clear();
            titleName.VerticalAlignment = VerticalAlignment.Center;
            facts.FontSize = 12; facts.Opacity = .85;
            title.Children.Add(titleName); title.Children.Add(facts);
            button.Content = title; button.Tag = title;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            button.BorderThickness = new(0, 0, 0, 1);
        }
        AutomationProperties.SetName(button, $"{name}, {SizeText.Format(contribution.Bytes)}, {share} of parent. {contribution.Path} {type}");
        if (binStorage) AutomationProperties.SetHelpText(button, RecycleBinService.StorageDescription);
        if (contribution.Link >= 0 && scan.EntryPath(contribution.Link) is not null)
        {
            button.ContextMenu = new ContextMenu();
            button.ContextMenuOpening += (_, args) =>
            {
                if (!PrepareEntryMenu(button.ContextMenu, scan, contribution.Link)) args.Handled = true;
            };
        }
        button.Click += async (_, _) =>
        {
            if (contribution.Link >= 0)
            {
                await NavigateToEntryAsync(contribution.Link);
                FocusExplorerContent();
            }
            else
            {
                await BrowseAsync(async cancellation =>
                {
                    if (_explorer!.IsInRemovedBranch(folder.LinkIndex)) return;
                    var ancestors = AncestorLinks(scan, folder.LinkIndex);
                    while (ancestors.TryPop(out int ancestor))
                        if (!_explorer!.IsExpanded(ancestor))
                            _explorer.Expand(ancestor, await ChildOrderAsync(scan.Entry(ancestor).FileIndex, cancellation));
                    if (!_explorer!.IsExpanded(folder.LinkIndex)) _explorer.Expand(folder.LinkIndex, await ChildOrderAsync(folder.FileIndex, cancellation));
                    SelectTree(folder.LinkIndex);
                    await DisplayEntryAsync(folder.LinkIndex, cancellation);
                    _selectionIsGroup = true;
                    UpdateExplorerActions();
                    if (_compactExplorer) ListViewButton.IsChecked = true;
                });
                FocusExplorerContent();
            }
        };
        return button;
    }

    private void ClearMap()
    {
        foreach (var button in SpaceMap.Buttons)
            if (button.ContextMenu is { } menu) { menu.IsOpen = false; menu.Items.Clear(); }
        SpaceMap.Children.Clear();
        SpaceMap.Weights = [];
        UpdateMapLegend();
    }

    private void UpdateMapColors()
    {
        if (SpaceMap is null) return;
        bool dark = Background is SolidColorBrush brush && brush.Color.R + brush.Color.G + brush.Color.B < 384;
        Brush ColorFor(SpaceKind kind, bool alternate = false)
        {
            if (SystemParameters.HighContrast) return SystemColors.ControlBrush;
            string color = (kind, dark) switch
            {
                (SpaceKind.Project, false) => "#DCEBF4", (SpaceKind.Project, true) => "#2F4655",
                (SpaceKind.Cache, false) => "#F3E8CB", (SpaceKind.Cache, true) => "#554932",
                (SpaceKind.Agent, false) => "#EADDF2", (SpaceKind.Agent, true) => "#4A3A54",
                (_, false) => "#DFE3E9", _ => "#373B42"
            };
            var value = (Color)ColorConverter.ConvertFromString(color);
            byte Tone(byte channel) => (byte)Math.Min(255, channel + (dark ? 18 : 12));
            if (alternate) value = Color.FromRgb(Tone(value.R), Tone(value.G), Tone(value.B));
            var result = new SolidColorBrush(value); result.Freeze(); return result;
        }
        Brush frame = SystemParameters.HighContrast ? SystemColors.ControlTextBrush
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? "#69717B" : "#A9AFB8"));
        Brush parent = SystemParameters.HighContrast ? SystemColors.ControlBrush
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? "#30353C" : "#DCE0E6"));
        SpaceMap.Background = SystemParameters.HighContrast ? SystemColors.ControlBrush
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? "#1E2023" : "#D2D5DA"));
        int sibling = 0;
        foreach (var button in SpaceMap.Buttons)
            if (button.DataContext is SpaceContribution item)
            {
                button.Background = item.Children is { Count: > 0 } || item.Link == -2 ? parent : ColorFor(item.Kind, sibling++ % 2 == 0);
                button.BorderBrush = frame; button.Foreground = Foreground;
            }
        ProjectSwatch.Background = ColorFor(SpaceKind.Project); CacheSwatch.Background = ColorFor(SpaceKind.Cache);
        AgentSwatch.Background = ColorFor(SpaceKind.Agent); OtherSwatch.Background = ColorFor(SpaceKind.Other);
        UpdateMapLegend();
    }

    private void UpdateMapLegend()
    {
        if (ProjectLegend is null) return;
        var kinds = SpaceMap.Buttons.Select(button => (SpaceContribution)button.DataContext)
            .Select(item => item.Children is { Count: > 0 } || item.Link == -2 ? SpaceKind.Other : item.Kind).ToHashSet();
        // This key describes the current folder, including nested contributors
        // whose tiles may be collapsed to fit. Its footprint is stable on resize.
        // A neutral-only map needs no color key. High contrast uses one system color.
        bool show = !SystemParameters.HighContrast && kinds.Any(kind => kind != SpaceKind.Other);
        ProjectLegend.Visibility = show && kinds.Contains(SpaceKind.Project) ? Visibility.Visible : Visibility.Collapsed;
        CacheLegend.Visibility = show && kinds.Contains(SpaceKind.Cache) ? Visibility.Visible : Visibility.Collapsed;
        AgentLegend.Visibility = show && kinds.Contains(SpaceKind.Agent) ? Visibility.Visible : Visibility.Collapsed;
        OtherLegend.Visibility = show && kinds.Contains(SpaceKind.Other) ? Visibility.Visible : Visibility.Collapsed;
    }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == BackgroundProperty || e.Property == ForegroundProperty) UpdateMapColors();
    }
}
