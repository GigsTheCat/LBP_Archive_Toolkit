using LbpArchiveToolkit.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows.Data;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class ObjectUsagesDialogViewModel : ViewModelBase
    {
        private readonly Action<string>? _onCreatorClicked;
        private readonly Action<long>? _onLevelClicked;

        public ObservableCollection<ObjectLineageItem> Levels { get; } = new();
        public ICollectionView LevelsView { get; }
        public string Title { get; }
        public string SummaryText { get; }
        public bool IsEmpty => Levels.Count == 0;
        public bool ShowNoResults => !IsEmpty && VisibleCount == 0;

        public int VisibleCount
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                    OnPropertyChanged(nameof(ShowNoResults));
            }
        }

        public string FilterText
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    LevelsView.Refresh();
                    VisibleCount = LevelsView.Cast<ObjectLineageItem>().Count();
                }
            }
        } = "";

        public ICommand CloseCommand { get; }
        public ICommand ClearFilterCommand { get; }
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

            Title = string.IsNullOrWhiteSpace(originLevelName)
                ? "OBJECT USAGES"
                : $"OBJECT USAGES — {originLevelName}";

            foreach (var level in levels)
                Levels.Add(level);

            SummaryText = IsEmpty
                ? "No levels were found using objects from this level."
                : hasMoreThanLimit
                    ? "Showing the top 500 levels using objects from this level (sorted by object count):"
                    : $"Found {levels.Count:N0} {(levels.Count == 1 ? "level" : "levels")} using objects from this level (sorted by object count):";
            LevelsView = CollectionViewSource.GetDefaultView(Levels);
            LevelsView.Filter = item => MatchesFilter(item as ObjectLineageItem, FilterText);
            VisibleCount = LevelsView.Cast<ObjectLineageItem>().Count();

            CloseCommand = new RelayCommand(_ => RequestClose?.Invoke());
            ClearFilterCommand = new RelayCommand(_ => FilterText = "");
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

        internal static bool MatchesFilter(ObjectLineageItem? item, string? query)
        {
            if (item == null || string.IsNullOrWhiteSpace(query)) return true;
            var trimmed = query.Trim();
            return item.LevelName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(item.Creator)
                    && item.Creator.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
        }
    }
}
