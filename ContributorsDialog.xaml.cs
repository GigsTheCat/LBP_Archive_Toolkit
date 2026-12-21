using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.ViewModels;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;

namespace LbpArchiveToolkit
{
    public partial class ContributorsDialog : Window
    {
        public ContributorsDialog(List<string> contributors, List<string> objectContributors, List<ObjectLineageItem> objectOrigins, Action<string> onCreatorClicked, Action<long> onLevelClicked, IViewService? viewService)
        {
            InitializeComponent();

            LbpArchiveToolkit.Utils.BorderlessWindowFix.Apply(this);
            LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetViewService(this, viewService);

            var viewModel = new ContributorsDialogViewModel(viewService, contributors, objectContributors, objectOrigins, onCreatorClicked, onLevelClicked);
            viewModel.RequestClose += () => Close();
            DataContext = viewModel;
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }
    }
}
