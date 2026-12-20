using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.ViewModels;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;

namespace LbpArchiveToolkit
{
    public partial class ObjectUsagesDialog : Window
    {
        public ObjectUsagesDialog(List<ObjectLineageItem> levels, bool hasMoreThanLimit, string originLevelName, Action<string> onCreatorClicked, Action<long> onLevelClicked, IViewService viewService)
        {
            InitializeComponent();

            LbpArchiveToolkit.Utils.BorderlessWindowFix.Apply(this);
            LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetViewService(this, viewService);

            var viewModel = new ObjectUsagesDialogViewModel(viewService, levels, hasMoreThanLimit, originLevelName, onCreatorClicked, onLevelClicked);
            viewModel.RequestClose += () => Close();
            DataContext = viewModel;
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }
    }
}
