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
