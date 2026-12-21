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
    public class ContributorsDialogViewModel : ViewModelBase
    {
        private readonly Action<string>? _onCreatorClicked;
        private readonly Action<long>? _onLevelClicked;

        public ObservableCollection<string> Contributors { get; } = new();
        public ObservableCollection<string> ObjectContributors { get; } = new();
        public bool HasContributors => Contributors.Count > 0;
        public bool HasObjectContributors => ObjectContributors.Count > 0;
        public bool HasAnyContributors => HasContributors || HasObjectContributors;

        public ObservableCollection<ObjectLineageItem> ObjectOrigins { get; } = new();
        public ICollectionView ObjectOriginsView { get; }
        public bool HasObjectOrigins => ObjectOrigins.Count > 0;
        public string ObjectOriginsHeader { get; }

        public int VisibleOriginsCount
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                    OnPropertyChanged(nameof(ShowNoOriginResults));
            }
        }

        public bool ShowNoOriginResults => HasObjectOrigins && VisibleOriginsCount == 0;

        public string FilterText
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    ObjectOriginsView.Refresh();
                    VisibleOriginsCount = ObjectOriginsView.Cast<ObjectLineageItem>().Count();
                }
            }
        } = "";

        public ICommand CloseCommand { get; }
        public ICommand ClearFilterCommand { get; }
        public ICommand ContributorClickedCommand { get; }
        public ICommand OriginLevelClickedCommand { get; }
        public ICommand OriginCreatorClickedCommand { get; }

        public Action? RequestClose { get; set; }

        public ContributorsDialogViewModel(
            IViewService? viewService,
            List<string> contributors,
            List<string> objectContributors,
            List<ObjectLineageItem> objectOrigins,
            Action<string>? onCreatorClicked,
            Action<long>? onLevelClicked)
            : base(viewService)
        {
            _onCreatorClicked = onCreatorClicked;
            _onLevelClicked = onLevelClicked;

            foreach (var contributor in contributors)
                Contributors.Add(contributor);
            foreach (var contributor in objectContributors)
                ObjectContributors.Add(contributor);
            foreach (var origin in objectOrigins)
                ObjectOrigins.Add(origin);

            ObjectOriginsHeader = objectOrigins.Any(o => o.ObjectCount > 0)
                ? $"Uses {objectOrigins.Sum(o => o.ObjectCount):N0} object(s) from these levels:"
                : "Uses objects from these levels:";

            ObjectOriginsView = CollectionViewSource.GetDefaultView(ObjectOrigins);
            ObjectOriginsView.Filter = item => ObjectUsagesDialogViewModel.MatchesFilter(item as ObjectLineageItem, FilterText);
            VisibleOriginsCount = ObjectOriginsView.Cast<ObjectLineageItem>().Count();

            CloseCommand = new RelayCommand(_ => RequestClose?.Invoke());
            ClearFilterCommand = new RelayCommand(_ => FilterText = "");
            ContributorClickedCommand = new RelayCommand(parameter =>
            {
                if (parameter is string handle && !string.IsNullOrWhiteSpace(handle))
                {
                    RequestClose?.Invoke();
                    _onCreatorClicked?.Invoke(handle);
                }
            });
            OriginLevelClickedCommand = new RelayCommand(parameter =>
            {
                if (parameter is ObjectLineageItem item)
                {
                    RequestClose?.Invoke();
                    _onLevelClicked?.Invoke(item.LevelId);
                }
            });
            OriginCreatorClickedCommand = new RelayCommand(parameter =>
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
