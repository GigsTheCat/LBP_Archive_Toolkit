using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LbpArchiveToolkit.Controls
{
    public partial class LevelIconBadge : UserControl
    {
        public static readonly DependencyProperty IconSourceProperty =
            DependencyProperty.Register(nameof(IconSource), typeof(object), typeof(LevelIconBadge), new PropertyMetadata(null));
        public object? IconSource { get => GetValue(IconSourceProperty); set => SetValue(IconSourceProperty, value); }

        public static readonly DependencyProperty IsLockedProperty =
            DependencyProperty.Register(nameof(IsLocked), typeof(bool), typeof(LevelIconBadge), new PropertyMetadata(false));
        public bool IsLocked { get => (bool)GetValue(IsLockedProperty); set => SetValue(IsLockedProperty, value); }

        public static readonly DependencyProperty IsMmPickProperty =
            DependencyProperty.Register(nameof(IsMmPick), typeof(bool), typeof(LevelIconBadge), new PropertyMetadata(false));
        public bool IsMmPick { get => (bool)GetValue(IsMmPickProperty); set => SetValue(IsMmPickProperty, value); }

        public static readonly DependencyProperty IconScaleProperty =
            DependencyProperty.Register(nameof(IconScale), typeof(double), typeof(LevelIconBadge), new PropertyMetadata(1.0));
        public double IconScale { get => (double)GetValue(IconScaleProperty); set => SetValue(IconScaleProperty, value); }

        public static readonly DependencyProperty IconStatusTextProperty =
            DependencyProperty.Register(nameof(IconStatusText), typeof(string), typeof(LevelIconBadge), new PropertyMetadata(""));
        public string IconStatusText { get => (string)GetValue(IconStatusTextProperty); set => SetValue(IconStatusTextProperty, value); }

        public static readonly DependencyProperty IsHeartedProperty =
            DependencyProperty.Register(nameof(IsHearted), typeof(bool), typeof(LevelIconBadge), new PropertyMetadata(false));
        public bool IsHearted { get => (bool)GetValue(IsHeartedProperty); set => SetValue(IsHeartedProperty, value); }

        public static readonly DependencyProperty CopyImageCommandProperty =
            DependencyProperty.Register(nameof(CopyImageCommand), typeof(ICommand), typeof(LevelIconBadge), new PropertyMetadata(null));
        public ICommand? CopyImageCommand { get => (ICommand?)GetValue(CopyImageCommandProperty); set => SetValue(CopyImageCommandProperty, value); }

        public static readonly DependencyProperty SaveImageCommandProperty =
            DependencyProperty.Register(nameof(SaveImageCommand), typeof(ICommand), typeof(LevelIconBadge), new PropertyMetadata(null));
        public ICommand? SaveImageCommand { get => (ICommand?)GetValue(SaveImageCommandProperty); set => SetValue(SaveImageCommandProperty, value); }

        public LevelIconBadge()
        {
            InitializeComponent();
        }
    }
}
