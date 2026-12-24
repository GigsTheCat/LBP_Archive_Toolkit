using LbpArchiveToolkit.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class ObjectUsagesDialogViewModel : ViewModelBase
    {
        private readonly Action<string>? _onCreatorClicked;
        private readonly Action<long>? _onLevelClicked;

        public ObservableCollection<ObjectLineageItem> Levels { get; } = new();
        public string Title { get; } = "OBJECT USAGES";
        public string SummaryText { get; }
        public bool IsEmpty => Levels.Count == 0;

        public ICommand CloseCommand { get; }
        public ICommand LevelClickedCommand { get; }
        public ICommand CreatorClickedCommand { get; }

        public Action? RequestClose { get; set; }

        public ObjectUsagesDialogViewModel(
            IViewService? viewService,
            List<ObjectLineageItem> levels,
            bool hasMoreThanLimit,
            string originLevelName,
            Action<string>? onCreatorClicked,
            Action<long>? onLevelClicked)
            : base(viewService)
        {
            _onCreatorClicked = onCreatorClicked;
            _onLevelClicked = onLevelClicked;

            _ = originLevelName;

            foreach (var level in levels)
                Levels.Add(level);

            SummaryText = IsEmpty
                ? "No levels were found using objects from this level."
                : hasMoreThanLimit
                    ? "Showing the top 500 levels using objects from this level (sorted by object count):"
                    : $"Found {levels.Count:N0} {(levels.Count == 1 ? "level" : "levels")} using objects from this level (sorted by object count):";
            CloseCommand = new RelayCommand(_ => RequestClose?.Invoke());
            LevelClickedCommand = new RelayCommand(parameter =>
            {
                if (parameter is ObjectLineageItem item)
                {
                    RequestClose?.Invoke();
                    _onLevelClicked?.Invoke(item.LevelId);
                }
            });
            CreatorClickedCommand = new RelayCommand(parameter =>
            {
                if (parameter is ObjectLineageItem item && item.HasKnownCreator)
                {
                    RequestClose?.Invoke();
                    _onCreatorClicked?.Invoke(item.Creator);
                }
            });
        }
    }
}
