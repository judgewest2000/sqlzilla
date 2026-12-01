using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.Text;

namespace Sqlzilla.Views;

/// <summary>View-model for one query window in the vertical tab list; mirrors a <see cref="TabViewItem"/> in the (strip-hidden) TabView.</summary>
public sealed class TabListEntry : ObservableObject
{
    private string _title = "";
    private string _detail = "";
    private string _toolTip = "";
    private string _databaseName = "";
    private string _serverName = "";
    private string _fileName = "";
    private Color _color;
    private bool _isSelected;
    private Visibility _dirtyVisibility = Visibility.Collapsed;

    public TabListEntry(TabViewItem tab, QueryTab query)
    {
        Tab = tab;
        Query = query;
    }

    public TabViewItem Tab { get; }
    public QueryTab Query { get; }

    public string Title { get => _title; set => SetProperty(ref _title, value); }
    public string Detail { get => _detail; set => SetProperty(ref _detail, value); }
    public string ToolTip { get => _toolTip; set => SetProperty(ref _toolTip, value); }
    public string DatabaseName { get => _databaseName; set => SetProperty(ref _databaseName, value); }
    public string ServerName { get => _serverName; set => SetProperty(ref _serverName, value); }

    /// <summary>Only shown when the query window is backed by a file on disk; untitled names (SQLQuery35.sql) add nothing.</summary>
    public string FileName
    {
        get => _fileName;
        set
        {
            if (!SetProperty(ref _fileName, value)) return;
            OnPropertyChanged(nameof(FileVisibility));
        }
    }

    public Visibility FileVisibility => _fileName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DirtyVisibility { get => _dirtyVisibility; set => SetProperty(ref _dirtyVisibility, value); }

    /// <summary>The server group's colour.</summary>
    public Color Color
    {
        get => _color;
        set
        {
            if (!SetProperty(ref _color, value)) return;
            OnPropertyChanged(nameof(Swatch));
            OnPropertyChanged(nameof(Background));
        }
    }

    /// <summary>The row's own group tint would hide the ListView's selection highlight, so the selected row is tinted more strongly.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value)) return;
            OnPropertyChanged(nameof(Background));
            OnPropertyChanged(nameof(TitleWeight));
        }
    }

    public Brush Swatch => new SolidColorBrush(_color);
    public Brush Background => new SolidColorBrush(GroupColors.WithAlpha(_color, _isSelected ? (byte)0x70 : (byte)0x24));
    public FontWeight TitleWeight => _isSelected ? FontWeights.SemiBold : FontWeights.Normal;
}
