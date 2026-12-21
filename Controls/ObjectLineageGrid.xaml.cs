using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LbpArchiveToolkit.Controls
{
    public partial class ObjectLineageGrid : UserControl
    {
        public static readonly DependencyProperty ItemsSourceProperty =
            DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(ObjectLineageGrid), new PropertyMetadata(null));
        public IEnumerable? ItemsSource { get => (IEnumerable?)GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }

        public static readonly DependencyProperty FilterTextProperty =
            DependencyProperty.Register(nameof(FilterText), typeof(string), typeof(ObjectLineageGrid),
                new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
        public string FilterText { get => (string)GetValue(FilterTextProperty); set => SetValue(FilterTextProperty, value); }

        public static readonly DependencyProperty ShowNoResultsProperty =
            DependencyProperty.Register(nameof(ShowNoResults), typeof(bool), typeof(ObjectLineageGrid), new PropertyMetadata(false));
        public bool ShowNoResults { get => (bool)GetValue(ShowNoResultsProperty); set => SetValue(ShowNoResultsProperty, value); }

        public static readonly DependencyProperty ClearFilterCommandProperty =
            DependencyProperty.Register(nameof(ClearFilterCommand), typeof(ICommand), typeof(ObjectLineageGrid), new PropertyMetadata(null));
        public ICommand? ClearFilterCommand { get => (ICommand?)GetValue(ClearFilterCommandProperty); set => SetValue(ClearFilterCommandProperty, value); }

        public static readonly DependencyProperty LevelClickedCommandProperty =
            DependencyProperty.Register(nameof(LevelClickedCommand), typeof(ICommand), typeof(ObjectLineageGrid), new PropertyMetadata(null));
        public ICommand? LevelClickedCommand { get => (ICommand?)GetValue(LevelClickedCommandProperty); set => SetValue(LevelClickedCommandProperty, value); }

        public static readonly DependencyProperty CreatorClickedCommandProperty =
            DependencyProperty.Register(nameof(CreatorClickedCommand), typeof(ICommand), typeof(ObjectLineageGrid), new PropertyMetadata(null));
        public ICommand? CreatorClickedCommand { get => (ICommand?)GetValue(CreatorClickedCommandProperty); set => SetValue(CreatorClickedCommandProperty, value); }

        public ObjectLineageGrid()
        {
            InitializeComponent();
        }
    }
}
