using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LbpArchiveToolkit.ViewModels
{
    public sealed class EarthViewerViewModel : ViewModelBase
    {
        private const int PlanetTexWidth = 768;
        private const int PlanetTexHeight = 384;

        private readonly IViewService _viewService;
        private readonly string _creatorHandle;
        private readonly CancellationTokenSource _lifetimeCts = new();
        private CancellationTokenSource? _iconLoadCts;
        private CancellationTokenSource? _stickerLoadCts;
        private CancellationTokenSource? _avatarLoadCts;
        private int _badgeLoadSeq;
        private bool _isCleanedUp;
        private bool _hasAutoSelectedProjection;

        public sealed record LoadedEarthDecoration(
            PlanetDecorationInfo Info,
            LbpCommonMeshes.LoadedLbpMeshAsset Asset,
            IReadOnlyList<DecodedStickerImage?>? BakedDiffuseOverrides = null);

        public sealed record StickerBakePayload(
            IReadOnlyList<PlanetDecalInfo> Decals,
            IReadOnlyDictionary<string, DecodedStickerImage> StickerCache,
            System.Windows.Rect? UvBounds);

        private byte[]? _basePlanetBgra;
        private BitmapSource? _basePlanetBitmap;
        private BitmapSource? _stickeredPlanetBitmap;
        private StickerBakePayload? _earthStickerBakePayload;
        private StickerBakePayload? _moonStickerBakePayload;
        private string _lastStickerStatusSuffix = string.Empty;
        private int _proceduralFallbackComposeRunning;
        // Single reference swap so background planet loads never tear against Export Planet clicks.
        private volatile Tuple<string, byte[]>? _cachedPlanetEntry;
        private List<LoadedEarthDecoration> _loadedDecorations = [];
        private List<LoadedEarthDecoration> _loadedMoonDecorations = [];
        private LbpCommonMeshes.LoadedLbpMeshAsset? _levelBadgeAsset;
        private LbpCommonMeshes.LoadedLbpMeshAsset? _adventureBadgeAsset;
        private LbpCommonMeshes.LoadedLbpMeshAsset? _realEarthAsset;
        private LbpCommonMeshes.LoadedLbpMeshAsset? _realMoonAsset;
        private int _realEarthEditorColor = -1;
        private int _realMoonEditorColor = -1;
        private List<LbpCommonMeshes.LoadedLbpMeshAsset> _loadedBackdropAssets = [];
        private List<LbpSpriteLightInfo> _loadedBackdropSpriteLights = [];
        private Dictionary<string, DecodedStickerImage> _loadedBackdropSpriteLightFalloffs = new(StringComparer.OrdinalIgnoreCase);
        private BitmapSource? _layeredPlanetBitmap;
        private BitmapSource? _layeredStickeredPlanetBitmap;
        private BitmapSource? _stickerOverlayBitmap;
        private BitmapSource? _moonStickerOverlayBitmap;
        private PlanetLevelData? _planetLevelData;
        private ConcurrentDictionary<string, LbpMaterialData?> _sharedMatMemo = new(StringComparer.OrdinalIgnoreCase);
        private ConcurrentDictionary<string, DecodedStickerImage?> _sharedTexMemo = new(StringComparer.OrdinalIgnoreCase);

        private void ResetSharedAssetMemos()
        {
            _sharedMatMemo = new ConcurrentDictionary<string, LbpMaterialData?>(StringComparer.OrdinalIgnoreCase);
            _sharedTexMemo = new ConcurrentDictionary<string, DecodedStickerImage?>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// When true (D3D11 renderer active), skips building unused procedural fallback
        /// layered planet bitmaps whenever the real <c>earth2</c> mesh loaded successfully.
        /// </summary>
        public bool PreferDirect3DStickerAtlas { get; set; }

        private string? _decorStatusNote;
        public IReadOnlyList<LoadedEarthDecoration> LoadedDecorations => _loadedDecorations;
        public IReadOnlyList<LoadedEarthDecoration> LoadedMoonDecorations => _loadedMoonDecorations;
        public LbpCommonMeshes.LoadedLbpMeshAsset? LevelBadgeAsset => _levelBadgeAsset;
        public LbpCommonMeshes.LoadedLbpMeshAsset? AdventureBadgeAsset => _adventureBadgeAsset;
        public LbpCommonMeshes.LoadedLbpMeshAsset? RealEarthAsset => _realEarthAsset;
        public LbpCommonMeshes.LoadedLbpMeshAsset? RealMoonAsset => _realMoonAsset;
        public int RealEarthEditorColor => _realEarthEditorColor;
        public int RealMoonEditorColor => _realMoonEditorColor;
        public IReadOnlyList<LbpCommonMeshes.LoadedLbpMeshAsset> LoadedBackdropAssets => _loadedBackdropAssets;
        public IReadOnlyList<LbpSpriteLightInfo> LoadedBackdropSpriteLights => _loadedBackdropSpriteLights;
        public IReadOnlyDictionary<string, DecodedStickerImage> LoadedBackdropSpriteLightFalloffs => _loadedBackdropSpriteLightFalloffs;
        public System.Numerics.Vector3 LoadedBackdropOffset => _planetLevelData?.Backdrop is { } bd
            ? new System.Numerics.Vector3(bd.BackdropOffsetX, bd.BackdropOffsetY, bd.BackdropOffsetZ)
            : System.Numerics.Vector3.Zero;
        public BitmapSource? StickerOverlayBitmap => _stickerOverlayBitmap;
        public BitmapSource? MoonStickerOverlayBitmap => _moonStickerOverlayBitmap;
        public StickerBakePayload? EarthStickerBakePayload => _earthStickerBakePayload;
        public StickerBakePayload? MoonStickerBakePayload => _moonStickerBakePayload;
        public byte[]? BasePlanetBgra => _basePlanetBgra;
        public int BasePlanetWidth => PlanetTexWidth;
        public int BasePlanetHeight => PlanetTexHeight;

        public void ReportEarthStickersApplied(int applied)
        {
            var payload = _earthStickerBakePayload;
            if (payload == null) return;
            int total = payload.Decals.Count;
            int missing = total - applied;
            string summary = missing > 0
                ? $"Stickers: {applied}/{total} ({missing} missing)"
                : $"Stickers: {applied}";
            PlanetsArchiveStatusText = summary + _lastStickerStatusSuffix;
        }

        private void EnsureProceduralStickerFallbackAsync()
        {
            if (_stickeredPlanetBitmap != null || _earthStickerBakePayload == null || _basePlanetBgra == null)
                return;
            if (Interlocked.Exchange(ref _proceduralFallbackComposeRunning, 1) != 0)
                return;

            var payload = _earthStickerBakePayload;
            var baseBgra = _basePlanetBgra;
            var token = _lifetimeCts.Token;
            _ = RunSafeAsync(async () =>
            {
                try
                {
                    var bmpBase = await Task.Run(() =>
                    {
                        var bgraCache = new Dictionary<string, DecodedStickerImage>(payload.StickerCache.Count, StringComparer.OrdinalIgnoreCase);
                        foreach (var kvp in payload.StickerCache)
                        {
                            var bgra = PlanetTextureCompositor.EnsureBgra(kvp.Value);
                            if (bgra.HasValue) bgraCache[kvp.Key] = bgra.Value;
                        }
                        return PlanetTextureCompositor.CompositeToBitmap(
                            baseBgra, PlanetTexWidth, PlanetTexHeight, payload.Decals, bgraCache, out _);
                    }, token).ConfigureAwait(false);

                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        if (_isCleanedUp || token.IsCancellationRequested) return;
                        _stickeredPlanetBitmap = bmpBase;
                        PushCurrentPlanetTexture();
                    }).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Exchange(ref _proceduralFallbackComposeRunning, 0);
                }
            }, "EarthViewerViewModel.EnsureProceduralStickerFallbackAsync");
        }
        public PlanetLevelData? PlanetLevelData => _planetLevelData;
        public PlanetBackdropData? PlanetBackdrop => _planetLevelData?.Backdrop;
        public PlanetGlobalSettingsData? PlanetGlobalSettings => _planetLevelData?.GlobalSettings;

        public ImageSource? CreatorAvatarSource
        {
            get => field;
            private set
            {
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(HasCreatorAvatar));
                    AvatarUpdated?.Invoke();
                }
            }
        }

        public bool HasCreatorAvatar => CreatorAvatarSource != null;

        public bool ShowAvatar
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    AvatarUpdated?.Invoke();
                }
            }
        } = true;

        public bool UsePlanetLighting
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    LightingUpdated?.Invoke();
                }
            }
        } = true;

        public bool ShowBackground
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    if (value && GameDataService.IsConfigured &&
                        _planetLevelData?.Backdrop != null &&
                        _loadedBackdropAssets.Count == 0 &&
                        _loadedBackdropSpriteLights.Count == 0)
                    {
                        int preferredGame = ResolveRenderPreferredGame(RenderGameModeIndex, _planetLevelData.RevisionHead);
                        _ = RunSafeAsync(
                            () => LoadBackdropPlanAsync(_planetLevelData.Backdrop, _sharedMatMemo, _sharedTexMemo, preferredGame, _lifetimeCts.Token),
                            "EarthViewerViewModel.LoadBackdropPlanAsync");
                    }
                    BackdropModelUpdated?.Invoke();
                }
            }
        } = true;

        private CreatorEarthData? _earthData;
        private List<EarthSlotItem> _allSlots = [];

        public string CreatorHandle => _creatorHandle;
        public string WindowTitle => $"Earth Viewer — {_creatorHandle}";

        public bool IsCreatorSelected
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(IsLevelDetailsVisible));
                }
            }
        }

        public bool IsLevelDetailsVisible => !IsCreatorSelected;

        public bool IsCreatorHearted =>
            !string.IsNullOrWhiteSpace(_creatorHandle) && HeartedCreatorsManager.IsHearted(_creatorHandle);

        public string HeartCreatorButtonText =>
            IsCreatorHearted ? "♡ UNHEART CREATOR" : "♥ HEART CREATOR";

        public bool HasContributorsTable => _viewService.HasContributorsTable;
        public bool HasObjectContributorsTable => _viewService.HasObjectContributorsTable;

        public string CreatorCommentsText =>
            UserInfo == null ? string.Empty : (UserInfo.CommentsEnabled ? "Comments enabled" : "Comments disabled");

        public void SelectCreator()
        {
            IsCreatorSelected = true;
            OnPropertyChanged(nameof(IsCreatorHearted));
            OnPropertyChanged(nameof(HeartCreatorButtonText));
            OnPropertyChanged(nameof(CreatorCommentsText));
        }

        public EarthUserInfo? UserInfo
        {
            get => field;
            private set
            {
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(UserStatsText));
                    OnPropertyChanged(nameof(PlanetsArchiveStatusText));
                    OnPropertyChanged(nameof(UserLocationText));
                    OnPropertyChanged(nameof(HasPlanetsResource));
                    OnPropertyChanged(nameof(CreatorCommentsText));
                    OnPropertyChanged(nameof(IsCreatorHearted));
                    OnPropertyChanged(nameof(HeartCreatorButtonText));
                    InvalidateCommands();
                }
            }
        }

        public string UserStatsText
        {
            get
            {
                if (UserInfo == null) return $"{_allSlots.Count:N0} archived level(s)";
                return $"{UserInfo.HeartCount:N0} ♥  ·  {_allSlots.Count:N0} archived  ·  LBP1: {UserInfo.Lbp1UsedSlots}  LBP2: {UserInfo.Lbp2UsedSlots}  LBP3: {UserInfo.Lbp3UsedSlots}";
            }
        }

        public string UserLocationText =>
            UserInfo != null && UserInfo.HasLocation
                ? $"Earth Coords: ({UserInfo.LocationX}, {UserInfo.LocationY})"
                : "Earth Coords: N/A";

        public string PlanetsArchiveStatusText
        {
            get => field;
            private set => SetProperty(ref field, value);
        } = "Checking planet stickers...";

        public bool ShowStickers
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    PushCurrentPlanetTexture();
                    StickerOverlayUpdated?.Invoke();
                    MoonStickerOverlayUpdated?.Invoke();
                }
            }
        } = true;

        public bool ShowLayers
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    if (!value && ShowStickers && _stickeredPlanetBitmap == null && _earthStickerBakePayload != null)
                        EnsureProceduralStickerFallbackAsync();
                    PushCurrentPlanetTexture();
                    GlobeModelUpdated?.Invoke();
                }
            }
        } = true;

        public bool ShowMoon
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    MoonModelUpdated?.Invoke();
                }
            }
        } = true;

        public bool ShowDecorations
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    DecorationsUpdated?.Invoke();
                    MoonDecorationsUpdated?.Invoke();
                }
            }
        } = true;

        public bool UseAuthenticBadges
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    PositionsInvalidated?.Invoke();
                }
            }
        } = GameDataService.IsConfigured;

        public BulkObservableCollection<EarthSlotItem> VisibleSlots { get; } = new();

        public EarthSlotItem? SelectedSlot
        {
            get => field;
            set
            {
                var previous = field;
                if (SetProperty(ref field, value))
                {
                    if (previous != null) previous.IsSelected = false;
                    if (value != null)
                    {
                        value.IsSelected = true;
                        IsCreatorSelected = false;
                    }

                    OnPropertyChanged(nameof(HasSelectedSlot));
                    OnPropertyChanged(nameof(SelectedLevelDescription));
                    OnPropertyChanged(nameof(SelectedIconStatusText));
                    OnPropertyChanged(nameof(SelectedIconScale));
                    OnPropertyChanged(nameof(SelectedIsHearted));
                    OnPropertyChanged(nameof(HeartLevelButtonText));
                    InvalidateCommands();
                    SelectionChanged?.Invoke(value);
                }
            }
        }

        public bool HasSelectedSlot => SelectedSlot != null;
        public bool HasPlanetsResource => UserInfo?.HasPlanetsResource == true;

        public string SelectedLevelDescription =>
            SelectedSlot == null
                ? string.Empty
                : (string.IsNullOrWhiteSpace(SelectedSlot.Level.Description)
                    ? "No description provided."
                    : SelectedSlot.Level.Description);

        public string SelectedIconStatusText =>
            SelectedSlot == null
                ? "Click a badge\non the Earth"
                : (SelectedSlot.IconSource != null ? string.Empty : "No icon\navailable");

        public double SelectedIconScale =>
            SelectedSlot?.Level.IsSubLevel == true ? 0.85 : 1.0;

        public bool SelectedIsHearted =>
            SelectedSlot != null && HeartedLevelsManager.IsHearted(SelectedSlot.Level.Id);

        public string HeartLevelButtonText =>
            SelectedIsHearted ? "♡ UNHEART LEVEL" : "♥ HEART LEVEL";

        public bool IsLoading
        {
            get => field;
            private set => SetProperty(ref field, value);
        }

        public string StatusText
        {
            get => field;
            set => SetProperty(ref field, value);
        } = "Loading creator Earth...";

        public string FilterText
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                    ApplyFilters();
            }
        } = string.Empty;

        public int GameFilterIndex
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                    ApplyFilters();
            }
        } = 0; // 0=All, 1=LBP1, 2=LBP2, 3=LBP3

        public bool ShowSubLevels
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                    ApplyFilters();
            }
        } = true;

        public int ProjectionModeIndex
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(ProjectionMode));
                    PositionsInvalidated?.Invoke();
                }
            }
        } = 0;

        /// <summary>
        /// Asset-version override for rendering the Earth: 0 = Auto (planet revision), 1 = LBP2, 2 = LBP3.
        /// </summary>
        public int RenderGameModeIndex
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    ReloadRenderAssetsForCurrentMode();
                }
            }
        } = 0;

        public EarthProjectionMode ProjectionMode => ProjectionModeIndex switch
        {
            1 => EarthProjectionMode.SignedInt16,
            2 => EarthProjectionMode.CraterRing,
            _ => EarthProjectionMode.SphericalUInt16
        };

        public bool AutoRotate
        {
            get => field;
            set => SetProperty(ref field, value);
        } = false;

        public bool ShowPins
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                    PositionsInvalidated?.Invoke();
            }
        } = true;

        public ICommand RefreshCommand { get; }
        public ICommand ExportPlanetCommand { get; }
        public ICommand ImportPlanetToGameCommand { get; }
        public ICommand ViewCreatorLevelsCommand { get; }
        public ICommand HeartCreatorCommand { get; }
        public ICommand ViewCreatorContributionsCommand { get; }
        public ICommand ViewCreatorObjectsCommand { get; }
        public ICommand DownloadAllCreatorLevelsCommand { get; }
        public ICommand BackToLevelCommand { get; }
        public ICommand CopyLevelIdCommand { get; }
        public ICommand CopyHashCommand { get; }
        public ICommand HeartLevelCommand { get; }
        public ICommand ExtractLevelCommand { get; }
        public ICommand CloseCommand { get; }

        public event Action? PositionsInvalidated;
        public event Action<EarthSlotItem>? IconUpdated;
        public event Action<BitmapSource>? PlanetTextureUpdated;
        public event Action? GlobeModelUpdated;
        public event Action? StickerOverlayUpdated;
        public event Action? MoonStickerOverlayUpdated;
        public event Action? MoonModelUpdated;
        public event Action? MoonDecorationsUpdated;
        public event Action? DecorationsUpdated;
        public event Action? AvatarUpdated;
        public event Action? LightingUpdated;
        public event Action? BackdropModelUpdated;
        public event Action<EarthSlotItem?>? SelectionChanged;
        public event Action<byte[], string>? RequestImportPlanet;
        public event Action? RequestClose;

        public EarthViewerViewModel(string creatorHandle, IViewService viewService, int initialGameFilterIndex = 0) : base(viewService)
        {
            _creatorHandle = creatorHandle ?? string.Empty;
            _viewService = viewService;
            GameFilterIndex = Math.Clamp(initialGameFilterIndex, 0, 3);
            RenderGameModeIndex = GameFilterIndex switch
            {
                2 => 1, // LBP2
                3 => 2, // LBP3
                _ => 0  // Auto (All Games / LBP1)
            };

            RefreshCommand = new AsyncRelayCommand(_ => LoadAsync(), _ => !IsLoading, ex => StatusText = $"Load failed: {ex.Message}");
            ExportPlanetCommand = new AsyncRelayCommand(_ => ExportPlanetAsync(), _ => !IsLoading && HasPlanetsResource,
                ex => _viewService.Alert($"Failed to export planet resource: {ex.Message}", "Export Failed"));
            ImportPlanetToGameCommand = new AsyncRelayCommand(_ => PrepareImportPlanetAsync(), _ => !IsLoading && HasPlanetsResource,
                ex => _viewService.Alert($"Failed to prepare planet import: {ex.Message}", "Import Failed"));
            ViewCreatorLevelsCommand = new RelayCommand(_ =>
            {
                RequestClose?.Invoke();
                _viewService.InitiateCreatorSearch(_creatorHandle);
            }, _ => !string.IsNullOrWhiteSpace(_creatorHandle));

            HeartCreatorCommand = new RelayCommand(_ => ToggleHeartCreator(), _ => !string.IsNullOrWhiteSpace(_creatorHandle));

            ViewCreatorContributionsCommand = new RelayCommand(_ =>
            {
                RequestClose?.Invoke();
                _viewService.InitiateContributionsSearch(_creatorHandle);
            }, _ => !string.IsNullOrWhiteSpace(_creatorHandle) && _viewService.HasContributorsTable);

            ViewCreatorObjectsCommand = new RelayCommand(_ =>
            {
                RequestClose?.Invoke();
                _viewService.InitiateObjectsSearch(_creatorHandle);
            }, _ => !string.IsNullOrWhiteSpace(_creatorHandle) && _viewService.HasObjectContributorsTable);

            DownloadAllCreatorLevelsCommand = new AsyncRelayCommand(async _ =>
            {
                var userItem = BuildCreatorUserItem();
                RequestClose?.Invoke();
                await _viewService.InitiateBatchDownloadAsync(userItem);
            }, _ => !string.IsNullOrWhiteSpace(_creatorHandle), ex => _viewService.Alert($"Batch download failed: {ex.Message}", "Error"));

            BackToLevelCommand = new RelayCommand(_ => IsCreatorSelected = false, _ => HasSelectedSlot);

            CopyLevelIdCommand = new RelayCommand(_ =>
            {
                if (SelectedSlot != null)
                {
                    _viewService.SetClipboardText(SelectedSlot.Level.Id.ToString());
                    StatusText = $"Copied Level ID: {SelectedSlot.Level.Id}";
                }
            }, _ => SelectedSlot != null);

            CopyHashCommand = new RelayCommand(_ =>
            {
                if (!string.IsNullOrEmpty(SelectedSlot?.Level.Hash))
                {
                    _viewService.SetClipboardText(SelectedSlot.Level.Hash);
                    StatusText = "Copied level root hash.";
                }
            }, _ => SelectedSlot != null && !string.IsNullOrEmpty(SelectedSlot.Level.Hash));

            HeartLevelCommand = new AsyncRelayCommand(_ => ToggleHeartSelectedLevelAsync(), _ => SelectedSlot != null,
                ex => _viewService.Alert($"Failed to update heart: {ex.Message}", "Error"));

            ExtractLevelCommand = new AsyncRelayCommand(async _ =>
            {
                if (SelectedSlot == null) return;
                await LevelExtractionService.ExtractLevelsAsync([SelectedSlot.Level], _viewService);
            }, _ => SelectedSlot != null, ex => _viewService.Alert($"Extraction failed: {ex.Message}", "Error"));

            CloseCommand = new RelayCommand(_ => RequestClose?.Invoke());
        }

        private void InvalidateCommands()
        {
            (RefreshCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ExportPlanetCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ImportPlanetToGameCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (CopyLevelIdCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (CopyHashCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (HeartLevelCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ExtractLevelCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (HeartCreatorCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ViewCreatorContributionsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ViewCreatorObjectsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (DownloadAllCreatorLevelsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (BackToLevelCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
        }

        private UserItem BuildCreatorUserItem() => new()
        {
            NpHandle = !string.IsNullOrWhiteSpace(UserInfo?.NpHandle) ? UserInfo.NpHandle : _creatorHandle,
            IconHash = UserInfo?.IconHash ?? string.Empty,
            HeartCount = UserInfo?.HeartCount ?? 0,
            Lbp1UsedSlots = UserInfo?.Lbp1UsedSlots ?? 0,
            Lbp2UsedSlots = UserInfo?.Lbp2UsedSlots ?? 0,
            Lbp3UsedSlots = UserInfo?.Lbp3UsedSlots ?? 0
        };

        private void ToggleHeartCreator()
        {
            if (string.IsNullOrWhiteSpace(_creatorHandle)) return;
            if (HeartedCreatorsManager.IsHearted(_creatorHandle))
            {
                HeartedCreatorsManager.Remove(_creatorHandle);
                StatusText = $"Unhearted creator {_creatorHandle}.";
            }
            else
            {
                HeartedCreatorsManager.Add(BuildCreatorUserItem());
                StatusText = $"Hearted creator {_creatorHandle}.";
            }
            OnPropertyChanged(nameof(IsCreatorHearted));
            OnPropertyChanged(nameof(HeartCreatorButtonText));
        }

        public async Task LoadAsync()
        {
            if (_isCleanedUp) return;

            CancelCts(ref _iconLoadCts);
            CancelCts(ref _stickerLoadCts);
            CancelCts(ref _avatarLoadCts);
            ResetSharedAssetMemos();
            IsLoading = true;
            StatusText = $"Loading Earth for {_creatorHandle}...";
            InvalidateCommands();

            try
            {
                if (_basePlanetBitmap == null)
                {
                    await Task.Run(EnsureBasePlanetTexture, _lifetimeCts.Token);
                    if (_isCleanedUp) return;
                    PushCurrentPlanetTexture();
                }

                var data = await _viewService.DatabaseService.GetCreatorEarthDataAsync(_creatorHandle, _lifetimeCts.Token);
                if (_isCleanedUp) return;

                _earthData = data;
                _allSlots = data.Slots;
                UserInfo = data.User;

                if (!_hasAutoSelectedProjection)
                {
                    _hasAutoSelectedProjection = true;
                    // Fall back to Crater Ring layout automatically when slot coordinates aren't available.
                    if (!data.HasSlotLocationColumns || (data.Slots.Count > 0 && !data.HasAnyNonZeroSlotLocation))
                    {
                        ProjectionModeIndex = 2;
                    }
                }

                ApplyFilters();

                if (_allSlots.Count == 0)
                {
                    StatusText = $"No archived levels found for {_creatorHandle}.";
                }
                else if (!data.HasSlotLocationColumns)
                {
                    StatusText = $"Loaded {_allSlots.Count:N0} level(s) using Crater Ring layout (locationX/Y columns missing).";
                }
                else if (!data.HasAnyNonZeroSlotLocation)
                {
                    StatusText = $"Loaded {_allSlots.Count:N0} level(s) using Crater Ring layout (all stored coords are 0,0).";
                }
                else
                {
                    StatusText = $"Loaded {_allSlots.Count:N0} level(s). Drag to orbit, scroll to zoom, click any badge.";
                }

                _ = RunSafeAsync(() => LoadIconsAsync(_allSlots), "EarthViewerViewModel.LoadIconsAsync");
                _ = RunSafeAsync(() => LoadCreatorAvatarAsync(data.User.IconHash), "EarthViewerViewModel.LoadCreatorAvatarAsync");
                _ = RunSafeAsync(() => LoadCommonBadgeMeshesAsync(GetBadgePreferredGame()), "EarthViewerViewModel.LoadCommonBadgeMeshesAsync");
                _ = RunSafeAsync(() => LoadPlanetStickersAsync(data), "EarthViewerViewModel.LoadPlanetStickersAsync");
            }
            catch (OperationCanceledException)
            {
                // Window closed or refreshed.
            }
            catch (Exception ex)
            {
                LogManager.Log("EarthViewerViewModel.LoadAsync", ex);
                StatusText = $"Failed to load Earth data: {ex.Message}";
            }
            finally
            {
                IsLoading = false;
                InvalidateCommands();
            }
        }

        public void ApplyFilters()
        {
            var previousSelectedId = SelectedSlot?.Level.Id;
            string search = (FilterText ?? string.Empty).Trim();

            var filtered = _allSlots.Where(s =>
            {
                if (!ShowSubLevels && s.Level.IsSubLevel)
                    return false;

                if (GameFilterIndex > 0 && s.GameVersion != GameFilterIndex)
                    return false;

                if (!string.IsNullOrEmpty(search) &&
                    (s.Level.LevelName == null || !s.Level.LevelName.Contains(search, StringComparison.OrdinalIgnoreCase)))
                    return false;

                return true;
            }).ToList();

            VisibleSlots.Clear();
            VisibleSlots.AddRange(filtered);

            if (previousSelectedId.HasValue)
            {
                SelectedSlot = filtered.FirstOrDefault(s => s.Level.Id == previousSelectedId.Value);
            }
            else if (filtered.Count > 0 && SelectedSlot == null)
            {
                SelectedSlot = filtered[0];
            }

            PositionsInvalidated?.Invoke();
        }

        private async Task LoadIconsAsync(List<EarthSlotItem> slots)
        {
            if (_isCleanedUp || slots.Count == 0) return;

            var localCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            var previousCts = Interlocked.Exchange(ref _iconLoadCts, localCts);
            previousCts?.Cancel();

            using var throttle = new SemaphoreSlim(4, 4);
            var token = localCts.Token;

            try
            {
                var tasks = new List<Task>(slots.Count);
                // Prioritize higher-hearted/visible slots first (already ordered by hearts DESC from DB).
                foreach (var slot in slots)
                {
                    if (string.IsNullOrEmpty(slot.Level.IconHash) || slot.IconSource != null)
                        continue;

                    tasks.Add(Task.Run(async () =>
                    {
                        await throttle.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (token.IsCancellationRequested || _isCleanedUp) return;

                            var img = await IconLoaderService.LoadIconSourceAsync(
                                slot.Level.IconHash,
                                _viewService.HttpClient,
                                _viewService,
                                token,
                                slot.GameVersion).ConfigureAwait(false);

                            if (img == null || token.IsCancellationRequested || _isCleanedUp) return;

                            await _viewService.InvokeOnUIThreadAsync(() =>
                            {
                                if (_isCleanedUp || token.IsCancellationRequested) return;
                                slot.IconSource = img;
                                if (SelectedSlot == slot)
                                {
                                    OnPropertyChanged(nameof(SelectedIconStatusText));
                                }
                                IconUpdated?.Invoke(slot);
                            }).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception ex)
                        {
                            LogManager.Log("EarthViewerViewModel.LoadIcon", ex);
                        }
                        finally
                        {
                            throttle.Release();
                        }
                    }, token));
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (ReferenceEquals(_iconLoadCts, localCts))
                    Interlocked.CompareExchange(ref _iconLoadCts, null, localCts);
                localCts.Dispose();
            }
        }

        private async Task LoadCreatorAvatarAsync(string iconHash)
        {
            if (_isCleanedUp) return;

            var localCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            var prev = Interlocked.Exchange(ref _avatarLoadCts, localCts);
            prev?.Cancel();
            var token = localCts.Token;

            try
            {
                if (string.IsNullOrWhiteSpace(iconHash))
                {
                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        if (!_isCleanedUp && !token.IsCancellationRequested)
                            CreatorAvatarSource = null;
                    }).ConfigureAwait(false);
                    return;
                }

                var img = await IconLoaderService.LoadIconSourceAsync(
                    iconHash,
                    _viewService.HttpClient,
                    _viewService,
                    token,
                    preferredGame: 3).ConfigureAwait(false);

                if (token.IsCancellationRequested || _isCleanedUp) return;

                await _viewService.InvokeOnUIThreadAsync(() =>
                {
                    if (_isCleanedUp || token.IsCancellationRequested) return;
                    CreatorAvatarSource = img as ImageSource;
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogManager.Log("EarthViewerViewModel.LoadCreatorAvatarAsync", ex);
            }
            finally
            {
                if (ReferenceEquals(_avatarLoadCts, localCts))
                    Interlocked.CompareExchange(ref _avatarLoadCts, null, localCts);
                localCts.Dispose();
            }
        }

        private async Task ToggleHeartSelectedLevelAsync()
        {
            var slot = SelectedSlot;
            if (slot == null) return;

            var lvl = slot.Level;
            if (HeartedLevelsManager.IsHearted(lvl.Id))
            {
                HeartedLevelsManager.Remove(lvl.Id);
            }
            else
            {
                if (string.IsNullOrEmpty(lvl.Hash) || lvl.Description == null)
                {
                    await _viewService.DatabaseService.FetchLevelDetailsAsync(lvl, _lifetimeCts.Token);
                }
                HeartedLevelsManager.Add(lvl);
            }

            OnPropertyChanged(nameof(SelectedIsHearted));
            OnPropertyChanged(nameof(HeartLevelButtonText));
        }

        public void SeedBasePlanetTexture(byte[] bgraPixels, BitmapSource bitmap)
        {
            if (_basePlanetBitmap != null) return;
            _basePlanetBgra = bgraPixels;
            _basePlanetBitmap = bitmap;
        }

        private void EnsureBasePlanetTexture()
        {
            if (_basePlanetBitmap != null) return;
            _basePlanetBgra = EarthTextureGenerator.GeneratePlanetBgra(_creatorHandle, PlanetTexWidth, PlanetTexHeight);
            var bmp = BitmapSource.Create(PlanetTexWidth, PlanetTexHeight, 96, 96, PixelFormats.Bgra32, null, _basePlanetBgra, PlanetTexWidth * 4);
            bmp.Freeze();
            _basePlanetBitmap = bmp;
        }

        private void PushCurrentPlanetTexture()
        {
            BitmapSource? bmp;
            if (ShowLayers && _layeredStickeredPlanetBitmap != null && ShowStickers)
                bmp = _layeredStickeredPlanetBitmap;
            else if (ShowLayers && _layeredPlanetBitmap != null)
                bmp = _layeredPlanetBitmap;
            else if (ShowStickers && _stickeredPlanetBitmap != null)
                bmp = _stickeredPlanetBitmap;
            else
                bmp = _basePlanetBitmap;

            if (bmp != null)
                PlanetTextureUpdated?.Invoke(bmp);
        }

        private int GetBadgePreferredGame() =>
            RenderGameModeIndex switch
            {
                1 => 2,
                2 => 3,
                _ => _planetLevelData != null ? InferPreferredGameVersion(_planetLevelData.RevisionHead) : 3
            };

        private void ReloadRenderAssetsForCurrentMode()
        {
            if (_isCleanedUp || _earthData == null) return;
            ResetSharedAssetMemos();
            _ = RunSafeAsync(() => LoadCommonBadgeMeshesAsync(GetBadgePreferredGame()), "EarthViewerViewModel.LoadCommonBadgeMeshesAsync");
            _ = RunSafeAsync(() => LoadPlanetStickersAsync(_earthData), "EarthViewerViewModel.LoadPlanetStickersAsync");
        }

        private async Task LoadPlanetStickersAsync(CreatorEarthData data)
        {
            if (_isCleanedUp) return;

            if (!data.HasPlanetsColumn)
            {
                PlanetsArchiveStatusText = "No user.planets column in DB";
                return;
            }

            string planetRef = data.User.PlanetsResourceRef;
            if (string.IsNullOrWhiteSpace(planetRef))
            {
                PlanetsArchiveStatusText = "No custom planet resource";
                return;
            }

            var localCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            var prev = Interlocked.Exchange(ref _stickerLoadCts, localCts);
            prev?.Cancel();
            var token = localCts.Token;

            try
            {
                var cached = _cachedPlanetEntry;
                byte[]? rawLevel = (cached != null && string.Equals(cached.Item1, planetRef, StringComparison.OrdinalIgnoreCase))
                    ? cached.Item2
                    : null;

                if (rawLevel == null)
                {
                    PlanetsArchiveStatusText = $"Fetching planet {TruncateHash(planetRef)}...";
                    rawLevel = await AssetDownloader.FetchResourceBytesAsync(
                        planetRef,
                        _viewService.HttpClient,
                        preferredGame: 3,
                        maxBytes: 16 * 1024 * 1024,
                        token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested || _isCleanedUp) return;
                if (rawLevel == null)
                {
                    await _viewService.InvokeOnUIThreadAsync(() =>
                        PlanetsArchiveStatusText = $"Planet {TruncateHash(planetRef)} unavailable").ConfigureAwait(false);
                    return;
                }

                _cachedPlanetEntry = Tuple.Create(planetRef, rawLevel);

                var container = await Task.Run(() => LbpResourceContainer.TryParse(rawLevel), token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _isCleanedUp) return;

                if (container == null)
                {
                    await _viewService.InvokeOnUIThreadAsync(() =>
                        PlanetsArchiveStatusText = "Could not parse planet LVL header").ConfigureAwait(false);
                    return;
                }

                var levelData = await Task.Run(() => PlanetLevelParser.Parse(container), token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _isCleanedUp) return;

                _planetLevelData = levelData;
                if (levelData.Backdrop != null)
                {
                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        if (_isCleanedUp || token.IsCancellationRequested) return;
                        LightingUpdated?.Invoke();
                    }).ConfigureAwait(false);
                }

                var earthBody = levelData.Earth;
                var moonBody = levelData.Moon;
                var parsedDecals = earthBody?.Stickers ?? [];
                var parsedDecors = earthBody?.Decorations ?? [];
                var parsedMoonDecals = moonBody?.Stickers ?? [];
                var parsedMoonDecors = moonBody?.Decorations ?? [];
                var earthOverrides = earthBody?.OverridesByRegion;
                _decorStatusNote = null;

                int renderPreferredGame = ResolveRenderPreferredGame(RenderGameModeIndex, levelData.RevisionHead);
                int earthMeshPreferredGame = InferPreferredGameVersion(levelData.RevisionHead);

                // Share memoized materials & textures across globe, moon, decorations, backdrop, and badges
                // so common maps are fetched, decoded, and stored in RAM/VRAM only once.
                var sharedMatMemo = _sharedMatMemo;
                var sharedTexMemo = _sharedTexMemo;

                if (parsedDecors.Count > 0)
                {
                    _ = RunSafeAsync(() => LoadDecorationsAsync(parsedDecors, renderPreferredGame, sharedMatMemo, sharedTexMemo, token), "EarthViewerViewModel.LoadDecorationsAsync");
                }
                if (parsedMoonDecors.Count > 0)
                {
                    _ = RunSafeAsync(() => LoadDecorationsAsync(parsedMoonDecors, renderPreferredGame, sharedMatMemo, sharedTexMemo, token, isMoon: true), "EarthViewerViewModel.LoadMoonDecorationsAsync");
                }

                if (ShowBackground && GameDataService.IsConfigured && levelData.Backdrop != null)
                {
                    _ = RunSafeAsync(() => LoadBackdropPlanAsync(levelData.Backdrop, sharedMatMemo, sharedTexMemo, renderPreferredGame, token), "EarthViewerViewModel.LoadBackdropPlanAsync");
                }

                // Resolve Planet Material layer textures (0..4) for both real earth2 mesh and procedural fallback.
                var layerTextures = new Dictionary<int, DecodedStickerImage>();
                int earthLayersResolved = 0;
                int earthLayersTotal = 0;
                int moonLayersResolved = 0;
                int moonLayersTotal = 0;

                if (earthBody != null && earthBody.MaterialOverrides.Count > 0)
                {
                    var activeEarthLayers = earthBody.MaterialOverrides.Where(o => o.MaterialRef.HasValue).ToList();
                    earthLayersTotal = activeEarthLayers.Count;

                    var layerTasks = activeEarthLayers.Select(async ov =>
                    {
                        var tex = await ResolveMaterialDiffuseTextureAsync(ov.MaterialRef!.Value, sharedMatMemo, sharedTexMemo, renderPreferredGame, token).ConfigureAwait(false);
                        return (ov.LayerIndex, Tex: tex);
                    }).ToArray();

                    var layerResults = await Task.WhenAll(layerTasks).ConfigureAwait(false);
                    if (token.IsCancellationRequested || _isCleanedUp) return;

                    foreach (var (layerIndex, tex) in layerResults)
                    {
                        if (tex.HasValue)
                        {
                            earthLayersResolved++;
                            if (layerIndex >= 0 && layerIndex <= 4)
                                layerTextures[layerIndex] = tex.Value;
                        }
                    }
                }

                // Keep cloth_earth.mol's UV unwrap matched to the planet archive's game version
                // (LBP3 re-unwrapped cloth_earth.mol's UvDecal chart, shifting LBP2 stickers left)
                // while allowing materials/textures/decorations to follow the user's RENDER switcher.
                System.Windows.Rect? stickerAtlasUvBounds = null;
                System.Windows.Rect? moonStickerAtlasUvBounds = null;
                if (GameDataService.IsConfigured)
                {
                    string earthMeshKey = earthBody?.MeshRef?.DisplayKey ?? $"{LbpCommonMeshes.EarthMeshGuid:x8}";
                    var earthTask = LbpCommonMeshes.LoadMeshAssetAsync(
                        earthMeshKey,
                        _viewService.HttpClient,
                        renderPreferredGame,
                        token,
                        sharedTexMemo,
                        sharedMatMemo,
                        earthOverrides,
                        applySkinning: true,
                        boneLocalPoses: earthBody?.BoneLocalPoses,
                        meshPreferredGame: earthMeshPreferredGame);

                    Task<LbpCommonMeshes.LoadedLbpMeshAsset?>? moonTask = null;
                    IReadOnlyList<PlanetRegionOverride>? activeMoonLayers = null;
                    if (moonBody != null)
                    {
                        activeMoonLayers = moonBody.MaterialOverrides.Where(o => o.MaterialRef.HasValue).ToList();
                        moonLayersTotal = activeMoonLayers.Count;
                        string moonMeshKey = moonBody.MeshRef?.DisplayKey ?? $"{LbpCommonMeshes.MoonMeshGuid:x8}";
                        moonTask = LbpCommonMeshes.LoadMeshAssetAsync(
                            moonMeshKey,
                            _viewService.HttpClient,
                            renderPreferredGame,
                            token,
                            sharedTexMemo,
                            sharedMatMemo,
                            moonBody.OverridesByRegion,
                            applySkinning: true,
                            boneLocalPoses: moonBody.BoneLocalPoses,
                            meshPreferredGame: earthMeshPreferredGame);
                    }

                    if (moonTask != null)
                        await Task.WhenAll(earthTask, moonTask).ConfigureAwait(false);
                    else
                        await earthTask.ConfigureAwait(false);

                    var realEarth = earthTask.Result;
                    if (realEarth != null)
                        stickerAtlasUvBounds = LbpCommonMeshes.GetEffectiveDecalUvBounds(realEarth);

                    var realMoon = moonTask?.Result;
                    if (realMoon != null && activeMoonLayers != null)
                    {
                        moonStickerAtlasUvBounds = LbpCommonMeshes.GetEffectiveDecalUvBounds(realMoon);
                        moonLayersResolved = activeMoonLayers.Count(o => o.MaterialRef.HasValue && sharedMatMemo.TryGetValue(o.MaterialRef.Value.DisplayKey, out var md) && md != null);
                    }

                    if (!token.IsCancellationRequested && !_isCleanedUp && (realEarth != null || realMoon != null))
                    {
                        await _viewService.InvokeOnUIThreadAsync(() =>
                        {
                            if (_isCleanedUp || token.IsCancellationRequested) return;
                            _realEarthAsset = realEarth;
                            _realMoonAsset = realMoon;
                            _realEarthEditorColor = earthBody?.EditorColor ?? -1;
                            _realMoonEditorColor = moonBody?.EditorColor ?? -1;
                            GlobeModelUpdated?.Invoke();
                            MoonModelUpdated?.Invoke();
                        }).ConfigureAwait(false);
                    }
                }

                // Rebuild procedural fallback texture with custom layer 0..4 elevation bands only when needed
                // (skipped under D3D11 when the real earth2 mesh is active and ignores the procedural fallback).
                byte[]? layeredBgra = null;
                bool hasRealEarth = _realEarthAsset != null;
                if (layerTextures.Count > 0 && !(PreferDirect3DStickerAtlas && hasRealEarth))
                {
                    var bgraLayers = LbpCommonMeshes.EnsureBgraMap(layerTextures);
                    layeredBgra = await Task.Run(() =>
                        EarthTextureGenerator.GeneratePlanetBgra(_creatorHandle, PlanetTexWidth, PlanetTexHeight, bgraLayers), token).ConfigureAwait(false);
                    var layeredBmp = BitmapSource.Create(PlanetTexWidth, PlanetTexHeight, 96, 96, PixelFormats.Bgra32, null, layeredBgra, PlanetTexWidth * 4);
                    layeredBmp.Freeze();
                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        if (_isCleanedUp || token.IsCancellationRequested) return;
                        _layeredPlanetBitmap = layeredBmp;
                        PushCurrentPlanetTexture();
                    }).ConfigureAwait(false);
                }

                string layerNote = earthLayersTotal > 0 ? $" · Layers: {earthLayersResolved}/{earthLayersTotal}" : string.Empty;
                string moonNote = moonLayersTotal > 0 ? $" · Moon: {moonLayersResolved}/{moonLayersTotal}" : string.Empty;
                string bgNote = levelData.Backdrop?.BackdropPlanRef is { IsGuid: true } bpRef
                    ? $" · BG #{bpRef.Guid}"
                    : (levelData.Backdrop?.MainSettings != null ? " · Light" : string.Empty);

                if (parsedDecals.Count == 0 && parsedMoonDecals.Count == 0)
                {
                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        _moonStickerOverlayBitmap = null;
                        MoonStickerOverlayUpdated?.Invoke();
                        string decorPart = _decorStatusNote != null
                            ? $" · {_decorStatusNote}"
                            : (parsedDecors.Count > 0
                                ? $" · loading {parsedDecors.Count} decor(s)..."
                                : (levelData.TotalMeshDependencies > 0 ? $" · {levelData.TotalMeshDependencies} mesh(es)" : string.Empty));
                        PlanetsArchiveStatusText = decorPart.Length > 0
                            ? $"0 stickers{layerNote}{moonNote}{bgNote}{decorPart}"
                            : $"Planet loaded (0 stickers{layerNote}{moonNote}{bgNote})";
                    }).ConfigureAwait(false);
                    return;
                }

                var uniqueRefs = parsedDecals
                    .Concat(parsedMoonDecals)
                    .Select(d => d.TextureRef)
                    .DistinctBy(r => r.DisplayKey, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                await _viewService.InvokeOnUIThreadAsync(() =>
                    PlanetsArchiveStatusText = $"Loading {uniqueRefs.Count} sticker texture(s)...").ConfigureAwait(false);

                var stickerCache = new ConcurrentDictionary<string, DecodedStickerImage>(StringComparer.OrdinalIgnoreCase);
                using var throttle = new SemaphoreSlim(4, 4);

                var fetchTasks = uniqueRefs.Select(texRef => Task.Run(async () =>
                {
                    await throttle.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (token.IsCancellationRequested || _isCleanedUp) return;
                        byte[]? rawTex = await AssetDownloader.FetchResourceBytesAsync(
                            texRef.DisplayKey,
                            _viewService.HttpClient,
                            preferredGame: 3,
                            maxBytes: 8 * 1024 * 1024,
                            token).ConfigureAwait(false);
                        if (rawTex == null || token.IsCancellationRequested || _isCleanedUp) return;

                        // Keep BC1/BC2/BC3 blocks compressed for direct D3D11 GPU decal baking when possible.
                        var decoded = PreferDirect3DStickerAtlas && hasRealEarth
                            ? PlanetTextureCompositor.DecodeTextureForGpu(rawTex)
                            : PlanetTextureCompositor.DecodeStickerToBgra(rawTex);
                        if (decoded.HasValue)
                        {
                            stickerCache[texRef.DisplayKey] = decoded.Value;
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        LogManager.Log("EarthViewerViewModel.FetchStickerTexture", ex);
                    }
                    finally
                    {
                        throttle.Release();
                    }
                }, token)).ToList();

                await Task.WhenAll(fetchTasks).ConfigureAwait(false);
                if (token.IsCancellationRequested || _isCleanedUp || _basePlanetBgra == null) return;

                string statusSuffix = layerNote + moonNote + bgNote;
                if (levelData.TotalMeshDependencies > 0)
                    statusSuffix += $" · {levelData.TotalMeshDependencies} mesh(es)";
                if (_decorStatusNote != null)
                    statusSuffix += $" · {_decorStatusNote}";

                // Fast path: D3D11 bakes decals straight into VRAM (no CPU BlitDecal, no BitmapSource round-trip,
                // and skips unused procedural globe compositing while the real earth2 mesh is active).
                if (PreferDirect3DStickerAtlas && hasRealEarth)
                {
                    var earthPayload = parsedDecals.Count > 0
                        ? new StickerBakePayload(parsedDecals, stickerCache, stickerAtlasUvBounds)
                        : null;
                    var moonPayload = parsedMoonDecals.Count > 0
                        ? new StickerBakePayload(parsedMoonDecals, stickerCache, moonStickerAtlasUvBounds)
                        : null;
                    int resolvedFallback = parsedDecals.Count(d => stickerCache.ContainsKey(d.TextureRef.DisplayKey));

                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        if (_isCleanedUp || token.IsCancellationRequested) return;
                        _lastStickerStatusSuffix = statusSuffix;
                        _earthStickerBakePayload = earthPayload;
                        _moonStickerBakePayload = moonPayload;
                        _stickerOverlayBitmap = null;
                        _moonStickerOverlayBitmap = null;
                        _stickeredPlanetBitmap = null;
                        _layeredStickeredPlanetBitmap = null;

                        int missing = parsedDecals.Count - resolvedFallback;
                        string summary = missing > 0
                            ? $"Stickers: {resolvedFallback}/{parsedDecals.Count} ({missing} missing)"
                            : $"Stickers: {resolvedFallback}";
                        PlanetsArchiveStatusText = summary + statusSuffix;

                        StickerOverlayUpdated?.Invoke();
                        MoonStickerOverlayUpdated?.Invoke();
                    }).ConfigureAwait(false);
                    return;
                }

                var (composited, layeredComposited, stickerOverlay, moonStickerOverlay, applied) = await Task.Run(() =>
                {
                    BitmapSource? bmpBase = null;
                    BitmapSource? bmpOverlay = null;
                    BitmapSource? bmpLayered = null;
                    int count = 0;

                    if (parsedDecals.Count > 0)
                    {
                        bmpBase = PlanetTextureCompositor.CompositeToBitmap(
                            _basePlanetBgra,
                            PlanetTexWidth,
                            PlanetTexHeight,
                            parsedDecals,
                            stickerCache,
                            out count);
                        int stickerAtlasSize = stickerAtlasUvBounds is { IsEmpty: false } sb && (sb.Width > 1.5 || sb.Height > 1.5)
                            ? 2048
                            : 1024;
                        bmpOverlay = PlanetTextureCompositor.CompositeStickersTransparentToBitmap(
                            stickerAtlasSize,
                            stickerAtlasSize,
                            parsedDecals,
                            stickerCache,
                            out _,
                            stickerAtlasUvBounds);
                        if (layeredBgra != null)
                        {
                            bmpLayered = PlanetTextureCompositor.CompositeToBitmap(
                                layeredBgra,
                                PlanetTexWidth,
                                PlanetTexHeight,
                                parsedDecals,
                                stickerCache,
                                out _);
                        }
                    }

                    BitmapSource? bmpMoonOverlay = null;
                    if (parsedMoonDecals.Count > 0)
                    {
                        int moonAtlasSize = moonStickerAtlasUvBounds is { IsEmpty: false } msb && (msb.Width > 1.5 || msb.Height > 1.5)
                            ? 2048
                            : 1024;
                        bmpMoonOverlay = PlanetTextureCompositor.CompositeStickersTransparentToBitmap(
                            moonAtlasSize,
                            moonAtlasSize,
                            parsedMoonDecals,
                            stickerCache,
                            out _,
                            moonStickerAtlasUvBounds);
                    }

                    return (bmpBase, bmpLayered, bmpOverlay, bmpMoonOverlay, count);
                }, token).ConfigureAwait(false);

                if (token.IsCancellationRequested || _isCleanedUp) return;

                await _viewService.InvokeOnUIThreadAsync(() =>
                {
                    if (_isCleanedUp || token.IsCancellationRequested) return;
                    _lastStickerStatusSuffix = statusSuffix;
                    _earthStickerBakePayload = null;
                    _moonStickerBakePayload = null;
                    if (composited != null) _stickeredPlanetBitmap = composited;
                    if (layeredComposited != null) _layeredStickeredPlanetBitmap = layeredComposited;
                    _stickerOverlayBitmap = stickerOverlay;
                    _moonStickerOverlayBitmap = moonStickerOverlay;
                    PushCurrentPlanetTexture();
                    StickerOverlayUpdated?.Invoke();
                    MoonStickerOverlayUpdated?.Invoke();

                    int missing = parsedDecals.Count - applied;
                    string summary = missing > 0
                        ? $"Stickers: {applied}/{parsedDecals.Count} ({missing} missing)"
                        : $"Stickers: {applied}";
                    PlanetsArchiveStatusText = summary + statusSuffix;
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogManager.Log("EarthViewerViewModel.LoadPlanetStickersAsync", ex);
                await _viewService.InvokeOnUIThreadAsync(() =>
                    PlanetsArchiveStatusText = $"Sticker load failed: {ex.Message}").ConfigureAwait(false);
            }
            finally
            {
                if (ReferenceEquals(_stickerLoadCts, localCts))
                    Interlocked.CompareExchange(ref _stickerLoadCts, null, localCts);
                localCts.Dispose();
            }
        }

        private async Task<DecodedStickerImage?> ResolveMaterialDiffuseTextureAsync(
            LbpResourceRef materialRef,
            ConcurrentDictionary<string, LbpMaterialData?> matMemo,
            ConcurrentDictionary<string, DecodedStickerImage?> texMemo,
            int preferredGame,
            CancellationToken token)
        {
            var matData = await LbpCommonMeshes.FetchMaterialDataAsync(
                materialRef, _viewService.HttpClient, preferredGame, matMemo, token).ConfigureAwait(false);

            var texRef = matData?.PrimaryTextureRef;
            if (!texRef.HasValue) return null;

            return await LbpCommonMeshes.FetchDecodedTextureAsync(
                texRef, null, null, _viewService.HttpClient, preferredGame, texMemo, token).ConfigureAwait(false);
        }

        private async Task LoadBackdropPlanAsync(
            PlanetBackdropData backdrop,
            ConcurrentDictionary<string, LbpMaterialData?> matMemo,
            ConcurrentDictionary<string, DecodedStickerImage?> texMemo,
            int preferredGame,
            CancellationToken token)
        {
            if (_isCleanedUp || !GameDataService.IsConfigured) return;

            try
            {
                var staticKeys = new List<string>();
                var staticKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var dynamicKeys = new List<string>();
                var dynamicKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var dynamicInstances = new List<LbpPlanMeshInstance>();
                var spriteLights = new List<LbpSpriteLightInfo>();
                var skippedParts = new List<string>();
                var visitedPlans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                PlanetBackdropData? embeddedBackdrop = null;

                void AddStaticKey(string key)
                {
                    if (!string.IsNullOrWhiteSpace(key) && staticKeySet.Add(key))
                        staticKeys.Add(key);
                }
                void AddDynamicKey(string key)
                {
                    if (!string.IsNullOrWhiteSpace(key) && dynamicKeySet.Add(key))
                        dynamicKeys.Add(key);
                }

                if (backdrop.BackdropMeshRef.HasValue)
                    AddStaticKey(backdrop.BackdropMeshRef.Value.DisplayKey);

                // BFS across the backdrop plan and up to 2 levels of nested PRef sub-plans.
                // When PLevelSettings.backdropMesh is explicitly set (e.g. Adria22-12-2002 using
                // env_tutorial_background.smh alongside a modded backdropPlan), render the explicit
                // backdropMesh directly instead of layering the plan's geometry on top (matching LBP).
                var planQueue = new Queue<(string Key, int Depth)>();
                if (!backdrop.BackdropMeshRef.HasValue && backdrop.BackdropPlanRef.HasValue)
                    planQueue.Enqueue((backdrop.BackdropPlanRef.Value.DisplayKey, 0));

                while (planQueue.Count > 0 && visitedPlans.Count < 16)
                {
                    if (token.IsCancellationRequested || _isCleanedUp) return;
                    var (planKey, depth) = planQueue.Dequeue();
                    if (!visitedPlans.Add(planKey)) continue;

                    byte[]? planBytes = await AssetDownloader.FetchResourceBytesAsync(
                        planKey,
                        _viewService.HttpClient,
                        preferredGame: preferredGame,
                        maxBytes: 12 * 1024 * 1024,
                        token).ConfigureAwait(false);
                    if (planBytes == null || token.IsCancellationRequested || _isCleanedUp) continue;

                    var info = LbpPlanReader.TryParseBackdrop(planBytes);
                    if (info == null) continue;

                    embeddedBackdrop ??= info.EmbeddedBackdrop;

                    foreach (var r in info.StaticMeshRefs)
                        AddStaticKey(r.DisplayKey);
                    foreach (var r in info.DynamicMeshRefs)
                        AddDynamicKey(r.DisplayKey);
                    if (info.DynamicMeshInstances is { Count: > 0 })
                        dynamicInstances.AddRange(info.DynamicMeshInstances);
                    if (info.SpriteLights is { Count: > 0 })
                        spriteLights.AddRange(info.SpriteLights);
                    if (info.SkippedPartSummaries is { Count: > 0 })
                        skippedParts.AddRange(info.SkippedPartSummaries);

                    if (depth < 2 && info.SubPlanRefs is { Count: > 0 })
                    {
                        foreach (var sub in info.SubPlanRefs)
                        {
                            if (!visitedPlans.Contains(sub.DisplayKey))
                                planQueue.Enqueue((sub.DisplayKey, depth + 1));
                        }
                    }
                }

                // Load BOTH static shells and dynamic animated/placed props (do not skip dynamic when static exists).
                var loaded = new List<LbpCommonMeshes.LoadedLbpMeshAsset>();
                var loadedDynamicKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                int staticLoaded = 0;
                int staticFailed = 0;
                using var backdropThrottle = new SemaphoreSlim(6, 6);
                var staticKeySlice = staticKeys.Take(48).ToList();
                var staticResults = await Task.WhenAll(staticKeySlice.Select(async key =>
                {
                    await backdropThrottle.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (token.IsCancellationRequested || _isCleanedUp) return null;
                        var smAsset = await LbpCommonMeshes.LoadStaticMeshAssetAsync(
                            key, _viewService.HttpClient, preferredGame, token, texMemo, matMemo).ConfigureAwait(false);
                        if (smAsset == null && !token.IsCancellationRequested && !_isCleanedUp)
                        {
                            byte[]? raw = await Services.AssetDownloader.FetchResourceBytesAsync(
                                key, _viewService.HttpClient, preferredGame, maxBytes: 16 * 1024 * 1024, token).ConfigureAwait(false);
                            if (raw == null || raw.Length == 0)
                            {
                                string detail = key.Length <= 8
                                    ? Services.GameDataService.DiagnoseGuidLookup(key, preferredGame)
                                    : "SHA-1 fetch returned null";
                                LogManager.LogInfo($"MissingStaticBackdrop({key})", $"Fetch failed: {detail}");
                            }
                            else
                            {
                                var c = LbpResourceContainer.TryParse(raw);
                                int hLen = Math.Min(8, raw.Length);
                                string hHex = Convert.ToHexString(raw, 0, hLen);
                                LogManager.LogInfo(
                                    $"MissingStaticBackdrop({key})",
                                    c == null
                                        ? $"Container parse failed: {raw.Length}B head=0x{hHex} ({LbpResourceContainer.DiagnoseParseFailure(raw)})"
                                        : $"StaticMesh parse failed: magic='{c.ResourceMagic}{(char)c.Method}' rev=0x{c.RevisionHead:X} meshInfo={(c.MeshInfo != null ? $"prims={c.MeshInfo.Primitives.Count},vBytes={c.MeshInfo.VertexStreamSize},iBytes={c.MeshInfo.IndexBufferSize}" : "null")} payload={c.Data.Length}B");
                            }
                        }
                        return smAsset;
                    }
                    finally
                    {
                        backdropThrottle.Release();
                    }
                })).ConfigureAwait(false);
                if (token.IsCancellationRequested || _isCleanedUp) return;

                foreach (var asset in staticResults)
                {
                    if (asset != null)
                    {
                        loaded.Add(asset);
                        staticLoaded++;
                    }
                    else
                    {
                        staticFailed++;
                    }
                }

                int dynLoaded = 0;
                int dynFailed = 0;
                int animLoaded = 0;
                var animInFlight = new ConcurrentDictionary<string, Lazy<Task<LbpAnimationData?>>>(StringComparer.OrdinalIgnoreCase);
                Task<LbpAnimationData?> FetchAnimAsync(string animKey)
                {
                    var lazy = animInFlight.GetOrAdd(animKey, key => new Lazy<Task<LbpAnimationData?>>(async () =>
                    {
                        byte[]? animBytes = await AssetDownloader.FetchResourceBytesAsync(
                            key, _viewService.HttpClient, preferredGame, maxBytes: 4 * 1024 * 1024, token).ConfigureAwait(false);
                        return animBytes != null ? LbpAnimationData.TryParse(animBytes) : null;
                    }, LazyThreadSafetyMode.ExecutionAndPublication));
                    return lazy.Value;
                }

                if (dynamicInstances.Count > 0)
                {
                    var dynSlice = dynamicInstances.Take(64).ToList();
                    var dynResults = await Task.WhenAll(dynSlice.Select(async inst =>
                    {
                        await backdropThrottle.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (token.IsCancellationRequested || _isCleanedUp)
                                return (Asset: (LbpCommonMeshes.LoadedLbpMeshAsset?)null, Key: inst.MeshRef.DisplayKey, HasAnim: false);

                            LbpAnimationData? animData = inst.AnimRef.HasValue
                                ? await FetchAnimAsync(inst.AnimRef.Value.DisplayKey).ConfigureAwait(false)
                                : null;

                            bool hasValidAnim = animData?.HasValidAnimation == true;
                            var asset = await LbpCommonMeshes.LoadMeshAssetAsync(
                                inst.MeshRef.DisplayKey,
                                _viewService.HttpClient,
                                preferredGame,
                                token,
                                texMemo,
                                matMemo,
                                applySkinning: true,
                                includeRawMeshForAnimation: hasValidAnim).ConfigureAwait(false);
                            if (asset == null)
                                return (Asset: (LbpCommonMeshes.LoadedLbpMeshAsset?)null, Key: inst.MeshRef.DisplayKey, HasAnim: false);

                            LbpCommonMeshes.BackdropAnimationInfo? animInfo = null;
                            bool loadedAnim = false;
                            if (hasValidAnim && animData != null && asset.RawMeshData != null)
                            {
                                animInfo = new LbpCommonMeshes.BackdropAnimationInfo(
                                    animData, inst.AnimPos, inst.AnimSpeed, inst.AnimLoop, inst.LoopStart, inst.LoopEnd);
                                loadedAnim = true;
                            }

                            return (
                                Asset: (LbpCommonMeshes.LoadedLbpMeshAsset?)(asset with
                                {
                                    WorldTransform = inst.WorldTransform,
                                    EditorColor = inst.EditorColor,
                                    Animation = animInfo
                                }),
                                Key: inst.MeshRef.DisplayKey,
                                HasAnim: loadedAnim);
                        }
                        finally
                        {
                            backdropThrottle.Release();
                        }
                    })).ConfigureAwait(false);
                    if (token.IsCancellationRequested || _isCleanedUp) return;

                    foreach (var (asset, key, loadedAnim) in dynResults)
                    {
                        if (asset != null)
                        {
                            loaded.Add(asset);
                            loadedDynamicKeys.Add(key);
                            if (loadedAnim) animLoaded++;
                            dynLoaded++;
                        }
                        else
                        {
                            dynFailed++;
                        }
                    }
                }

                if ((staticFailed > 0 || dynFailed > 0 || skippedParts.Count > 0) && (staticLoaded + dynLoaded == 0 || staticFailed > 0 || dynFailed > 0))
                {
                    string skippedStr = skippedParts.Count > 0 ? string.Join(" | ", skippedParts.Distinct().Take(8)) : "none";
                    static string FmtMat(LbpCommonMeshes.LoadedLbpMeshAsset a)
                    {
                        var wt = a.WorldTransform;
                        string mStr = wt.HasValue
                            ? $"t=({wt.Value.OffsetX:F0},{wt.Value.OffsetY:F0},{wt.Value.OffsetZ:F0}) d=({wt.Value.M11:F2},{wt.Value.M22:F2},{wt.Value.M33:F2})"
                            : "noWT";
                        int nDiff = 0, nOp = 0, nAdd = 0, nClip = 0, nGlass = 0;
                        foreach (var p in a.Primitives)
                        {
                            if (p.DiffuseTexture.HasValue || p.PreBakedDiffuse.HasValue) nDiff++;
                            if (p.OpacityTexture.HasValue) nOp++;
                            if (p.MaterialData?.IsAdditiveBlend == true) nAdd++;
                            if (p.MaterialData?.IsAlphaClip == true) nClip++;
                            if (p.MaterialData?.IsGlass == true) nGlass++;
                        }
                        return $"[c=({a.BoundsCenter.X:F0},{a.BoundsCenter.Y:F0},{a.BoundsCenter.Z:F0}) r={a.BoundsRadius:F0} bones={a.Bones.Length} anim={(a.Animation != null ? 1 : 0)} {mStr} prims={a.Primitives.Count}(diff={nDiff},op={nOp},add={nAdd},clip={nClip},gl={nGlass})]";
                    }
                    string loadedSummary = string.Join(" ", loaded.Select(FmtMat));
                    string missingDyn = string.Join(",", dynamicKeys.Where(k => !loadedDynamicKeys.Contains(k)).Take(8));
                    LogManager.Log("EarthViewerViewModel.BackdropDiagnostic",
                        new InvalidOperationException(
                            $"Backdrop diag (plan={backdrop.BackdropPlanRef?.DisplayKey ?? "none"}, static={staticLoaded}/{staticKeys.Count}, dynInst={dynLoaded}/{dynamicInstances.Count}, anim={animLoaded}, dynDeps={dynamicKeys.Count}, missingDyn=[{missingDyn}], lights={spriteLights.Count}, skipped=[{skippedStr}], loaded={loadedSummary})."));
                }

                // Fallback only for dependency meshes not already placed by exact PPos instances.
                if (loaded.Count == 0 && dynamicKeys.Count > 0)
                {
                    foreach (var key in dynamicKeys.Take(32))
                    {
                        if (token.IsCancellationRequested || _isCleanedUp || loadedDynamicKeys.Contains(key)) continue;
                        var asset = await LbpCommonMeshes.LoadMeshAssetAsync(
                            key, _viewService.HttpClient, preferredGame, token, texMemo, matMemo, applySkinning: true).ConfigureAwait(false);
                        if (asset != null) loaded.Add(asset);
                    }
                }

                // If the planet LVL lacked custom lighting (or kept C++ defaults) and the backdrop plan carries its own
                // PLevelSettings, adopt it so the backdrop matches its authored lighting/fog.
                bool applyEmbeddedLighting = false;
                if (embeddedBackdrop?.GetEffectiveSettings() != null &&
                    (backdrop.MainSettings == null || PlanetBackdropData.IsDefaultLevelSettings(backdrop.MainSettings)) &&
                    backdrop.Presets.Count == 0 &&
                    _planetLevelData != null)
                {
                    applyEmbeddedLighting = true;
                }

                if ((loaded.Count == 0 && spriteLights.Count == 0 && !applyEmbeddedLighting) ||
                    token.IsCancellationRequested || _isCleanedUp)
                {
                    if (!token.IsCancellationRequested && !_isCleanedUp)
                    {
                        string extraDiag = string.IsNullOrEmpty(backdrop.DiagnosticInfo) ? string.Empty : $", {backdrop.DiagnosticInfo}";
                        LogManager.Log("EarthViewerViewModel.LoadBackdropPlanAsync",
                            new InvalidOperationException(
                                $"Backdrop produced no renderable assets (plan={backdrop.BackdropPlanRef?.DisplayKey ?? "none"}, mesh={backdrop.BackdropMeshRef?.DisplayKey ?? "none"}, visitedPlans={visitedPlans.Count}, staticKeys={staticKeys.Count}, dynamicKeys={dynamicKeys.Count}, dynamicInstances={dynamicInstances.Count}, spriteLights={spriteLights.Count}{extraDiag})."));
                    }
                    return;
                }

                // Fetch optional PSpriteLight falloff textures in parallel (reusing shared memo + BCn path).
                var lightFalloffs = new Dictionary<string, DecodedStickerImage>(StringComparer.OrdinalIgnoreCase);
                var distinctFalloffRefs = spriteLights
                    .Where(l => l.FalloffTexture.HasValue)
                    .Select(l => l.FalloffTexture!.Value)
                    .DistinctBy(r => r.DisplayKey, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (distinctFalloffRefs.Count > 0)
                {
                    var falloffResults = await Task.WhenAll(distinctFalloffRefs.Select(async texRef =>
                    {
                        var img = await LbpCommonMeshes.FetchDecodedTextureAsync(
                            texRef, null, null, _viewService.HttpClient, preferredGame, texMemo, token).ConfigureAwait(false);
                        return (Key: texRef.DisplayKey, Img: img);
                    })).ConfigureAwait(false);
                    foreach (var (key, img) in falloffResults)
                    {
                        if (img.HasValue) lightFalloffs[key] = img.Value;
                    }
                }

                await _viewService.InvokeOnUIThreadAsync(() =>
                {
                    if (_isCleanedUp || token.IsCancellationRequested) return;
                    if (applyEmbeddedLighting && embeddedBackdrop != null && _planetLevelData != null)
                    {
                        var merged = backdrop with
                        {
                            MainSettings = embeddedBackdrop.MainSettings ?? backdrop.MainSettings,
                            Presets = embeddedBackdrop.Presets.Count > 0 ? embeddedBackdrop.Presets : backdrop.Presets,
                            BackgroundRepeatFlags = embeddedBackdrop.BackgroundRepeatFlags != 0 ? embeddedBackdrop.BackgroundRepeatFlags : backdrop.BackgroundRepeatFlags,
                            BackgroundSkyHeight = embeddedBackdrop.BackgroundSkyHeight > 0f ? embeddedBackdrop.BackgroundSkyHeight : backdrop.BackgroundSkyHeight
                        };
                        _planetLevelData = _planetLevelData with { Backdrop = merged };
                        LightingUpdated?.Invoke();
                    }
                    _loadedBackdropAssets = loaded;
                    _loadedBackdropSpriteLights = spriteLights;
                    _loadedBackdropSpriteLightFalloffs = lightFalloffs;
                    BackdropModelUpdated?.Invoke();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogManager.Log("EarthViewerViewModel.LoadBackdropPlanAsync", ex);
            }
        }

        private async Task LoadCommonBadgeMeshesAsync(int preferredGame)
        {
            if (_isCleanedUp || !GameDataService.IsConfigured) return;
            int seq = Interlocked.Increment(ref _badgeLoadSeq);
            var token = _lifetimeCts.Token;

            try
            {
                var matMemo = _sharedMatMemo;
                var texMemo = _sharedTexMemo;

                var levelTask = LbpCommonMeshes.LoadMeshAssetAsync(
                    $"{LbpCommonMeshes.LevelBadgeGuid:x8}", _viewService.HttpClient, preferredGame, token, texMemo, matMemo);
                var advTask = LbpCommonMeshes.LoadMeshAssetAsync(
                    $"{LbpCommonMeshes.AdventureBadgeGuid:x8}", _viewService.HttpClient, preferredGame, token, texMemo, matMemo);

                await Task.WhenAll(levelTask, advTask).ConfigureAwait(false);
                if (token.IsCancellationRequested || _isCleanedUp || seq != Volatile.Read(ref _badgeLoadSeq)) return;

                var levelAsset = await levelTask.ConfigureAwait(false);
                var advAsset = await advTask.ConfigureAwait(false);
                if (levelAsset == null && advAsset == null) return;

                await _viewService.InvokeOnUIThreadAsync(() =>
                {
                    if (_isCleanedUp || token.IsCancellationRequested || seq != Volatile.Read(ref _badgeLoadSeq)) return;
                    _levelBadgeAsset = levelAsset;
                    _adventureBadgeAsset = advAsset;
                    if (UseAuthenticBadges)
                        PositionsInvalidated?.Invoke();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogManager.Log("EarthViewerViewModel.LoadCommonBadgeMeshesAsync", ex);
            }
        }

        internal static int InferPreferredGameVersion(int revisionHead)
        {
            int version = revisionHead & 0xFFFF;
            if (version > 0 && version <= 0x272) return 1;
            if (version > 0 && version <= 0x3F8) return 2;
            return 3;
        }

        internal static int ResolveRenderPreferredGame(int renderGameModeIndex, int revisionHead) =>
            renderGameModeIndex switch
            {
                1 => 2, // LBP2
                2 => 3, // LBP3
                _ => InferPreferredGameVersion(revisionHead)
            };

        private async Task LoadDecorationsAsync(
            List<PlanetDecorationInfo> decorInfos,
            int preferredGame,
            ConcurrentDictionary<string, LbpMaterialData?> matMemo,
            ConcurrentDictionary<string, DecodedStickerImage?> texMemo,
            CancellationToken token,
            bool isMoon = false)
        {
            if (_isCleanedUp || decorInfos.Count == 0) return;

            var uniqueMeshKeys = decorInfos
                .Select(d => d.MeshRef.DisplayKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var assetCache = new ConcurrentDictionary<string, LbpCommonMeshes.LoadedLbpMeshAsset?>(StringComparer.OrdinalIgnoreCase);
            using var throttle = new SemaphoreSlim(4, 4);

            var tasks = uniqueMeshKeys.Select(key => Task.Run(async () =>
            {
                await throttle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (token.IsCancellationRequested || _isCleanedUp) return;
                    var asset = await LbpCommonMeshes.LoadMeshAssetAsync(
                        key, _viewService.HttpClient, preferredGame, token, texMemo, matMemo, preBakeDiffuse: false).ConfigureAwait(false);
                    assetCache[key] = asset;
                    if (asset == null && !token.IsCancellationRequested && !_isCleanedUp)
                    {
                        await DiagnoseMissingDecorationMeshAsync(key, preferredGame, isMoon, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    LogManager.Log("EarthViewerViewModel.LoadDecorationMesh", ex);
                }
                finally
                {
                    throttle.Release();
                }
            }, token)).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (token.IsCancellationRequested || _isCleanedUp) return;

            var bakedCache = new ConcurrentDictionary<(LbpMaterialData Mat, int EditorColor), DecodedStickerImage?>();
            var loaded = new List<LoadedEarthDecoration>(decorInfos.Count);
            await Task.Run(() =>
            {
                foreach (var info in decorInfos)
                {
                    if (token.IsCancellationRequested || _isCleanedUp) return;
                    if (!assetCache.TryGetValue(info.MeshRef.DisplayKey, out var asset) || asset == null)
                        continue;

                    DecodedStickerImage?[]? bakedOverrides = null;
                    for (int pi = 0; pi < asset.Primitives.Count; pi++)
                    {
                        var prim = asset.Primitives[pi];
                        var md = prim.MaterialData;
                        if (md?.HasComplexDiffuseGraph == true && !md.HasUvAnimation && !md.HasDualUvDiffuseMultiply &&
                            prim.DiffuseGraphTextures != null && prim.DiffuseGraphTextures.Count > 0)
                        {
                            var baked = bakedCache.GetOrAdd(
                                (md, info.EditorColor),
                                key =>
                                {
                                    var bgraGraph = LbpCommonMeshes.EnsureBgraMap(prim.DiffuseGraphTextures);
                                    return bgraGraph.Count > 0 ? key.Mat.TryBakeDiffuse(bgraGraph, key.EditorColor, maxBakeDim: 256) : null;
                                });
                            if (baked.HasValue)
                            {
                                bakedOverrides ??= new DecodedStickerImage?[asset.Primitives.Count];
                                bakedOverrides[pi] = baked;
                            }
                        }
                    }

                    loaded.Add(new LoadedEarthDecoration(info, asset, bakedOverrides));
                }
            }, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || _isCleanedUp) return;

            await _viewService.InvokeOnUIThreadAsync(() =>
            {
                if (_isCleanedUp || token.IsCancellationRequested) return;
                if (isMoon)
                {
                    _loadedMoonDecorations = loaded;
                    MoonDecorationsUpdated?.Invoke();
                    return;
                }
                _loadedDecorations = loaded;
                _decorStatusNote = $"Decors: {loaded.Count}/{decorInfos.Count}";
                DecorationsUpdated?.Invoke();
                string current = PlanetsArchiveStatusText ?? string.Empty;
                int loadingIdx = current.IndexOf(" · loading ", StringComparison.OrdinalIgnoreCase);
                if (loadingIdx >= 0 && current.EndsWith("decor(s)...", StringComparison.OrdinalIgnoreCase))
                    current = current[..loadingIdx];
                PlanetsArchiveStatusText = current.Length > 0
                    ? $"{current} · {_decorStatusNote}"
                    : _decorStatusNote;
            }).ConfigureAwait(false);
        }

        private async Task DiagnoseMissingDecorationMeshAsync(string meshKey, int preferredGame, bool isMoon, CancellationToken token)
        {
            string scope = isMoon ? "Moon" : "Earth";
            string ctx = $"EarthViewerViewModel.MissingDecor({scope} {_creatorHandle} {meshKey})";
            try
            {
                byte[]? meshBytes = await Services.AssetDownloader.FetchResourceBytesAsync(
                    meshKey, _viewService.HttpClient, preferredGame, maxBytes: 12 * 1024 * 1024, token).ConfigureAwait(false);
                if (meshBytes == null || meshBytes.Length == 0)
                {
                    string detail = meshKey.Length <= 8
                        ? Services.GameDataService.DiagnoseGuidLookup(meshKey, preferredGame)
                        : $"SHA-1 fetch returned null (server={ConfigManager.DownloadServer}).";
                    LogManager.LogInfo(ctx, $"Fetch failed (preferredGame={preferredGame}): {detail}");
                    return;
                }

                var container = LbpResourceContainer.TryParse(meshBytes);
                if (container == null)
                {
                    int headLen = Math.Min(8, meshBytes.Length);
                    string hex = Convert.ToHexString(meshBytes, 0, headLen);
                    string ascii = new string(meshBytes.Take(headLen).Select(b => b is >= 32 and <= 126 ? (char)b : '.').ToArray());
                    LogManager.LogInfo(ctx, $"Container parse failed: {meshBytes.Length}B, head=0x{hex} ('{ascii}').");
                    return;
                }

                var meshData = LbpMeshData.TryParse(container);
                if (meshData == null)
                {
                    string hdr = string.Empty;
                    if (container.Data.Length >= 28)
                    {
                        int nv = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(container.Data.AsSpan(0, 4));
                        int ni = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(container.Data.AsSpan(4, 4));
                        int sc = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(container.Data.AsSpan(16, 4));
                        int ac = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(container.Data.AsSpan(20, 4));
                        int mc = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(container.Data.AsSpan(24, 4));
                        hdr = $" nv={nv} ni={ni} streams={sc} attrs={ac} morphs={mc}";
                    }
                    LogManager.LogInfo(ctx,
                        $"Mesh parse failed: magic='{container.ResourceMagic}{(char)container.Method}' rev=0x{container.RevisionHead:X} ver=0x{container.Version:X} sub=0x{(container.RevisionHead >> 16):X} payload={container.Data.Length}B raw={meshBytes.Length}B{hdr}");
                    return;
                }

                if (meshData.Primitives.Count == 0)
                {
                    LogManager.LogInfo(ctx,
                        $"Mesh parsed with 0 primitives: magic='{container.ResourceMagic}{(char)container.Method}' rev=0x{container.RevisionHead:X} nv={meshData.NumVerts} ni={meshData.NumIndices} primType={meshData.PrimitiveType}.");
                    return;
                }

                int built = 0;
                foreach (var prim in meshData.Primitives)
                {
                    if (meshData.BuildRawGeometry(prim, uvChannel: 0, includeSourceIndices: false) != null)
                        built++;
                }

                string primSummary = string.Join(", ", meshData.Primitives.Take(6).Select(p =>
                    $"[first={p.FirstIndex},count={p.NumIndices},reg=0x{p.Region:X}]"));
                LogManager.LogInfo(ctx,
                    $"Mesh built {built}/{meshData.Primitives.Count} primitives: rev=0x{container.RevisionHead:X} nv={meshData.NumVerts} rawIdx={meshData.RawIndices.Length} primType={meshData.PrimitiveType} prims={primSummary}");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogManager.Log(ctx, ex);
            }
        }

        private async Task<byte[]?> FetchPlanetRawBytesAsync(string planetRef)
        {
            var cached = _cachedPlanetEntry;
            byte[]? rawBytes = (cached != null && string.Equals(cached.Item1, planetRef, StringComparison.OrdinalIgnoreCase))
                ? cached.Item2
                : null;

            if (rawBytes == null || rawBytes.Length == 0)
            {
                rawBytes = await Services.AssetDownloader.FetchResourceBytesAsync(
                    planetRef,
                    _viewService.HttpClient,
                    preferredGame: 3,
                    maxBytes: 16 * 1024 * 1024,
                    _lifetimeCts.Token);
            }

            if (rawBytes != null && rawBytes.Length > 0)
                _cachedPlanetEntry = Tuple.Create(planetRef, rawBytes);

            return rawBytes;
        }

        private async Task PrepareImportPlanetAsync()
        {
            if (_isCleanedUp || UserInfo == null || !UserInfo.HasPlanetsResource)
                return;

            string planetRef = UserInfo.PlanetsResourceRef;
            StatusText = $"Preparing planet {TruncateHash(planetRef)} for import...";
            byte[]? rawBytes = await FetchPlanetRawBytesAsync(planetRef);
            if (rawBytes == null || rawBytes.Length == 0)
            {
                StatusText = $"Could not fetch planet resource {TruncateHash(planetRef)}.";
                _viewService.Alert(
                    $"Planet resource '{planetRef}' could not be retrieved from the configured archive or local game data.",
                    "Import Unavailable");
                return;
            }

            RequestImportPlanet?.Invoke(rawBytes, _creatorHandle);
        }

        private async Task ExportPlanetAsync()
        {
            if (_isCleanedUp || UserInfo == null || !UserInfo.HasPlanetsResource)
                return;

            string planetRef = UserInfo.PlanetsResourceRef;
            string safeHandle = SanitizeFileName(_creatorHandle);
            string shortRef = planetRef.Length > 8 ? planetRef[..8] : planetRef;
            string defaultFileName = $"{safeHandle}_planet_{shortRef}.bin";

            string? savePath = _viewService.ShowSaveFileDialog(
                "LBP Level Resource (*.bin;*.lvl)|*.bin;*.lvl|All Files (*.*)|*.*",
                "Export Creator Planet Resource",
                defaultFileName);
            if (string.IsNullOrWhiteSpace(savePath))
                return;

            StatusText = $"Exporting planet {TruncateHash(planetRef)}...";
            byte[]? rawBytes = await FetchPlanetRawBytesAsync(planetRef);

            if (rawBytes == null || rawBytes.Length == 0)
            {
                StatusText = $"Could not fetch planet resource {TruncateHash(planetRef)}.";
                _viewService.Alert(
                    $"Planet resource '{planetRef}' could not be retrieved from the configured archive or local game data.",
                    "Export Unavailable");
                return;
            }

            await File.WriteAllBytesAsync(savePath, rawBytes, _lifetimeCts.Token);
            StatusText = $"Exported planet ({rawBytes.Length:N0} bytes) to {Path.GetFileName(savePath)}.";
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "creator";
            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (Array.IndexOf(invalid, chars[i]) >= 0)
                    chars[i] = '_';
            }
            return new string(chars);
        }

        private static string TruncateHash(string hash) =>
            hash.Length > 12 ? $"{hash[..8]}…{hash[^4..]}" : hash;

        public void Cleanup()
        {
            if (_isCleanedUp) return;
            _isCleanedUp = true;
            CancelCts(ref _iconLoadCts);
            CancelCts(ref _stickerLoadCts);
            CancelCts(ref _avatarLoadCts);
            _lifetimeCts.Cancel();
            _lifetimeCts.Dispose();
            _sharedMatMemo.Clear();
            _sharedTexMemo.Clear();
        }
    }
}
