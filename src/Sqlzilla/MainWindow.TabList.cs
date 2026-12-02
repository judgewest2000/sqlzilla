using System.Collections.ObjectModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sqlzilla.Services;
using Sqlzilla.Views;
using Windows.Foundation.Collections;
using Windows.System;

namespace Sqlzilla;

/// <summary>
/// Optional vertical tab list (left or right) for when there are lots of query windows. The TabView stays the single
/// source of truth (order, selection, content); in vertical mode its own strip is hidden and <see cref="TabList"/> mirrors it.
/// </summary>
public sealed partial class MainWindow
{
    private const double MinTabListWidth = 140;
    private const double MaxTabListWidth = 700;
    private const double MinTabListHeight = 120;

    private readonly Dictionary<TabViewItem, TabListEntry> _tabEntries = new();
    private readonly ObservableCollection<TabListEntry> _tabListEntries = new();
    private TabPosition _tabPosition = TabPosition.Top;
    private double _tabListWidth = SessionState.DefaultTabListWidth;
    private double _tabListHeight = SessionState.DefaultTabListHeight;
    private bool _syncingTabList;
    private bool _reorderingTabs;
    private string _tabListFilter = "";
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _tabListSearchTimer;

    private bool IsVerticalTabs => _tabPosition != TabPosition.Top;

    private ColumnDefinition? ActiveTabListColumn => _tabPosition switch
    {
        TabPosition.Left => LeftTabListColumn,
        TabPosition.Right => RightTabListColumn,
        _ => null,
    };

    private void InitTabList(SessionState state)
    {
        TabList.ItemsSource = _tabListEntries;
        Tabs.Loaded += (_, _) => ApplyTabStripVisibility();
        _tabPosition = state.TabPosition;
        _tabListWidth = state.TabListWidth > 0 ? Math.Clamp(state.TabListWidth, MinTabListWidth, MaxTabListWidth) : SessionState.DefaultTabListWidth;
        _tabListHeight = state.TabListHeight > 0 ? Math.Max(state.TabListHeight, MinTabListHeight) : SessionState.DefaultTabListHeight;
        ApplyTabPosition();
    }

    /// <summary>The list's width as the user last left it (the splitter resizes its column).</summary>
    private double CurrentTabListWidth =>
        ActiveTabListColumn is { Width.IsAbsolute: true } column && column.Width.Value > 0 ? column.Width.Value : _tabListWidth;

    /// <summary>The list's height under the explorer as the user last left it.</summary>
    private double CurrentTabListHeight =>
        _tabPosition == TabPosition.BelowServers && ExplorerTabListRow.Height is { IsAbsolute: true, Value: > 0 } height ? height.Value : _tabListHeight;

    private void SetTabPosition(TabPosition position)
    {
        if (position == _tabPosition) return;
        _tabListWidth = CurrentTabListWidth;
        _tabListHeight = CurrentTabListHeight;
        _tabPosition = position;
        ApplyTabPosition();
        QueueSessionSave();
    }

    private void ApplyTabPosition()
    {
        foreach (var editing in _tabEntries.Values.Where(e => e.IsEditingName).ToList()) CommitRenameTab(editing);
        foreach (var column in new[] { LeftTabListColumn, RightTabListColumn })
        {
            column.MinWidth = 0;
            column.MaxWidth = double.PositiveInfinity;
            column.Width = new GridLength(0);
        }

        var below = _tabPosition == TabPosition.BelowServers;
        MoveTabListPanel(below ? ExplorerPanel : QueryArea);
        ExplorerTabListRow.MinHeight = below ? MinTabListHeight : 0;
        ExplorerTabListRow.Height = new GridLength(below ? _tabListHeight : 0);
        ExplorerTabSplitter.Visibility = below ? Visibility.Visible : Visibility.Collapsed;
        if (below)
        {
            Grid.SetRow(TabListPanel, 4);
            Grid.SetColumn(TabListPanel, 0);
            TabListPanel.BorderThickness = new Thickness(0);
            TabListPanel.CornerRadius = new CornerRadius(0);
            TabListPanel.Padding = new Thickness(0);
        }
        else
        {
            Grid.SetRow(TabListPanel, 0);
            TabListPanel.Padding = new Thickness(4, 8, 4, 4);
        }

        var visibility = IsVerticalTabs ? Visibility.Visible : Visibility.Collapsed;
        TabListPanel.Visibility = visibility;
        TabListSplitter.Visibility = IsVerticalTabs && !below ? Visibility.Visible : Visibility.Collapsed;
        if (ActiveTabListColumn is { } active)
        {
            var left = _tabPosition == TabPosition.Left;
            active.MinWidth = MinTabListWidth;
            active.MaxWidth = MaxTabListWidth;
            active.Width = new GridLength(_tabListWidth);
            Grid.SetColumn(TabListPanel, left ? 0 : 2);
            TabListPanel.BorderThickness = left ? new Thickness(0, 1, 1, 0) : new Thickness(1, 1, 0, 0);
            TabListPanel.CornerRadius = left ? new CornerRadius(0, 8, 0, 0) : new CornerRadius(8, 0, 0, 0);
            // Straddles the list's inner edge; when the list is on the right the splitter sits in the column before it.
            Grid.SetColumn(TabListSplitter, left ? 0 : 1);
            TabListSplitter.Target = left ? 0 : 2;
            TabListSplitter.HorizontalAlignment = HorizontalAlignment.Right;
            TabListSplitter.Margin = new Thickness(0, 0, -6, 0);
        }
        ApplyTabStripVisibility();
        SyncTabList();
    }

    /// <summary>The one tab list panel moves between the query area (left/right) and the explorer (below the servers).</summary>
    private void MoveTabListPanel(Grid host)
    {
        // Parent isn't reliable before the window has loaded, so ask the panels themselves.
        if (host.Children.Contains(TabListPanel)) return;
        var other = ReferenceEquals(host, ExplorerPanel) ? QueryArea : ExplorerPanel;
        other.Children.Remove(TabListPanel);
        host.Children.Add(TabListPanel);
    }

    /// <summary>TabView has no vertical layout, so in vertical mode its horizontal strip (template part TabContainerGrid) is collapsed.</summary>
    private void ApplyTabStripVisibility()
    {
        Tabs.ApplyTemplate();
        if (FindDescendant(Tabs, "TabContainerGrid") is { } strip)
            strip.Visibility = IsVerticalTabs ? Visibility.Collapsed : Visibility.Visible;
    }

    private static FrameworkElement? FindDescendant(DependencyObject parent, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement { Name: var childName } element && childName == name) return element;
            if (FindDescendant(child, name) is { } found) return found;
        }
        return null;
    }

    private void Tabs_TabItemsChanged(TabView sender, IVectorChangedEventArgs args)
    {
        if (!_reorderingTabs) SyncTabList();
    }

    /// <summary>Brings the list into the TabView's order (only the tabs matching the filter) with the fewest moves, so its scroll position and selection survive.</summary>
    private void SyncTabList()
    {
        var all = Tabs.TabItems.OfType<TabViewItem>()
            .Select(tab => _tabEntries.GetValueOrDefault(tab))
            .OfType<TabListEntry>()
            .ToList();
        var wanted = all.Where(MatchesTabListFilter).ToList();
        _syncingTabList = true;
        try
        {
            for (var i = 0; i < wanted.Count; i++)
            {
                var at = _tabListEntries.IndexOf(wanted[i]);
                if (at == i) continue;
                if (at < 0) _tabListEntries.Insert(i, wanted[i]);
                else _tabListEntries.Move(at, i);
            }
            while (_tabListEntries.Count > wanted.Count) _tabListEntries.RemoveAt(_tabListEntries.Count - 1);
        }
        finally { _syncingTabList = false; }
        var filtering = _tabListFilter.Length > 0;
        TabListTitle.Text = filtering ? $"Query windows ({wanted.Count} of {all.Count})" : $"Query windows ({all.Count})";
        TabListEmptyHint.Text = $"No query windows match \u201C{_tabListFilter}\u201D.";
        TabListEmptyHint.Visibility = filtering && wanted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // Dragging a filtered list can't say where the hidden tabs go, so reordering waits until the filter is cleared.
        TabList.CanReorderItems = !filtering;
        TabList.CanDragItems = !filtering;
        SyncTabListSelection();
        UpdateOpenCounts();
    }

    private bool MatchesTabListFilter(TabListEntry entry)
    {
        if (_tabListFilter.Length == 0) return true;
        bool Matches(string text) => text.Contains(_tabListFilter, StringComparison.OrdinalIgnoreCase);
        return Matches(entry.Title) || Matches(entry.Detail) || Matches(entry.Query.Name) || Matches(entry.Query.Group.Name) || Matches(entry.Query.Description);
    }

    // ------------------------------------------------------------------ naming (a temporary label to tell windows on the same database apart)

    /// <summary>Opens the inline name box: on the top line of the entry in the vertical list, or in the tab header with tabs on top.</summary>
    private void StartRenameTab(TabListEntry entry)
    {
        foreach (var other in _tabEntries.Values.Where(e => e.IsEditingName && !ReferenceEquals(e, entry))) CommitRenameTab(other);
        Tabs.SelectedItem = entry.Tab;
        entry.EditName = entry.Query.Name;
        entry.IsEditingName = true;
        if (IsVerticalTabs) TabList.ScrollIntoView(entry);
        else UpdateTabHeader(entry);
    }

    private void CommitRenameTab(TabListEntry entry)
    {
        if (!entry.IsEditingName) return;
        entry.IsEditingName = false;
        entry.Query.Name = entry.EditName;   // raises StateChanged when it changes, which redraws the header
        UpdateTabHeader(entry);
    }

    private void CancelRenameTab(TabListEntry entry)
    {
        if (!entry.IsEditingName) return;
        entry.IsEditingName = false;
        UpdateTabHeader(entry);
    }

    private TextBox TopTabNameBox(TabListEntry entry)
    {
        var box = new TextBox
        {
            Text = entry.EditName, PlaceholderText = "Name this window", MinWidth = 140, MinHeight = 0, Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center, DataContext = entry,
        };
        box.TextChanged += (_, _) => entry.EditName = box.Text;
        box.Loaded += TabNameBox_Loaded;
        box.KeyDown += TabNameBox_KeyDown;
        box.LostFocus += TabNameBox_LostFocus;
        return box;
    }

    private void TabNameBox_Loaded(object sender, RoutedEventArgs e)
    {
        var box = (TextBox)sender;
        box.Focus(FocusState.Programmatic);
        box.SelectAll();
    }

    private void TabNameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (EntryOf(sender) is not { } entry) return;
        switch (e.Key)
        {
            case VirtualKey.Enter:
                CommitRenameTab(entry);
                entry.Query.FocusEditor();
                e.Handled = true;
                break;
            case VirtualKey.Escape:
                CancelRenameTab(entry);
                entry.Query.FocusEditor();
                e.Handled = true;
                break;
        }
    }

    private void TabNameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (EntryOf(sender) is { } entry) CommitRenameTab(entry);
    }

    private void TabListRename_Click(object sender, RoutedEventArgs e)
    {
        if (EntryOf(sender) is not { } entry) return;
        if (entry.IsEditingName) CommitRenameTab(entry);
        else StartRenameTab(entry);
    }

    private void TabListItem_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (EntryOf(sender) is { } entry) entry.IsHovered = true;
    }

    private void TabListItem_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (EntryOf(sender) is { } entry) entry.IsHovered = false;
    }

    private void TabListSearch_TextChanged(object sender, TextChangedEventArgs e) =>
        Debounce(ref _tabListSearchTimer, TabListSearch.Text, ApplyTabListSearch);

    private void ApplyTabListSearch()
    {
        var filter = TabListSearch.Text.Trim();
        if (filter == _tabListFilter) return;
        _tabListFilter = filter;
        SyncTabList();
    }

    private void TabListSearch_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Enter or VirtualKey.Down) Flush(_tabListSearchTimer, ApplyTabListSearch);
        switch (e.Key)
        {
            case VirtualKey.Escape when TabListSearch.Text.Length > 0:
                TabListSearch.Text = "";
                e.Handled = true;
                break;
            case VirtualKey.Enter when _tabListEntries.FirstOrDefault() is { } first:
                Tabs.SelectedItem = first.Tab;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, first.Query.FocusEditor);
                e.Handled = true;
                break;
            case VirtualKey.Down when _tabListEntries.Count > 0:
                TabList.Focus(FocusState.Keyboard);
                e.Handled = true;
                break;
        }
    }

    private void SyncTabListSelection()
    {
        var entry = Tabs.SelectedItem is TabViewItem tab ? _tabEntries.GetValueOrDefault(tab) : null;
        foreach (var other in _tabEntries.Values) other.IsSelected = ReferenceEquals(other, entry);
        if (entry != null && !_tabListEntries.Contains(entry)) entry = null;   // filtered out
        if (!ReferenceEquals(TabList.SelectedItem, entry))
        {
            _syncingTabList = true;
            try { TabList.SelectedItem = entry; }
            finally { _syncingTabList = false; }
        }
        if (entry != null && IsVerticalTabs) TabList.ScrollIntoView(entry);
    }

    private void TabList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTabList) return;
        if (TabList.SelectedItem is TabListEntry entry) Tabs.SelectedItem = entry.Tab;
        else SyncTabListSelection();   // a query window is always selected
    }

    /// <summary>Applies a drag-reorder in the list to the TabView, which decides the saved session order.</summary>
    private void TabList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        var selected = Tabs.SelectedItem;
        _reorderingTabs = true;
        try
        {
            for (var i = 0; i < _tabListEntries.Count; i++)
            {
                var tab = _tabListEntries[i].Tab;
                var at = Tabs.TabItems.IndexOf(tab);
                if (at < 0 || at == i) continue;
                Tabs.TabItems.RemoveAt(at);
                Tabs.TabItems.Insert(i, tab);
            }
        }
        finally { _reorderingTabs = false; }
        Tabs.SelectedItem = selected;
        SyncTabList();
        QueueSessionSave();
    }

    private static TabListEntry? EntryOf(object sender) => (sender as FrameworkElement)?.DataContext as TabListEntry;

    private async void TabListClose_Click(object sender, RoutedEventArgs e)
    {
        if (EntryOf(sender) is { } entry) await CloseTabAsync(entry.Tab);
    }

    private void TabListItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (EntryOf(sender) is not { } entry) return;
        e.Handled = true;
        var element = (FrameworkElement)sender;
        TabContextMenu(entry.Tab).ShowAt(element, new FlyoutShowOptions { Position = e.GetPosition(element) });
    }

    /// <summary>Middle-click closes, as it does on the horizontal tabs.</summary>
    private async void TabListItem_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(null).Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonReleased) return;
        if (EntryOf(sender) is not { } entry) return;
        e.Handled = true;
        await CloseTabAsync(entry.Tab);
    }

    private void TabPosition_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        foreach (var item in TabPositionItems()) menu.Items.Add(item);
        menu.ShowAt((FrameworkElement)sender);
    }

    private MenuFlyoutSubItem TabPositionSubMenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Tab position", Icon = new FontIcon { Glyph = "\uE8A9" } };
        foreach (var item in TabPositionItems()) sub.Items.Add(item);
        return sub;
    }

    private IEnumerable<MenuFlyoutItemBase> TabPositionItems()
    {
        yield return TabPositionItem(TabPosition.Top, "Tabs on top");
        yield return TabPositionItem(TabPosition.Left, "Tabs on the left");
        yield return TabPositionItem(TabPosition.Right, "Tabs on the right");
        yield return TabPositionItem(TabPosition.BelowServers, "Tabs below the servers");
    }

    private RadioMenuFlyoutItem TabPositionItem(TabPosition position, string text)
    {
        var item = new RadioMenuFlyoutItem { Text = text, GroupName = "TabPosition", IsChecked = _tabPosition == position };
        item.Click += (_, _) => SetTabPosition(position);
        return item;
    }
}
