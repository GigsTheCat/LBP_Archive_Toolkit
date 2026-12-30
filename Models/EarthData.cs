using System.Collections.Generic;
using System.ComponentModel;

namespace LbpArchiveToolkit.Models
{
    public sealed class EarthUserInfo
    {
        public string NpHandle { get; init; } = string.Empty;
        public string IconHash { get; init; } = string.Empty;
        public long HeartCount { get; init; }
        public int Lbp1UsedSlots { get; init; }
        public int Lbp2UsedSlots { get; init; }
        public int Lbp3UsedSlots { get; init; }
        public int TotalLevels => Lbp1UsedSlots + Lbp2UsedSlots + Lbp3UsedSlots;
        public ushort LocationX { get; init; }
        public ushort LocationY { get; init; }
        public bool HasLocation { get; init; }
        public string PlanetsResourceRef { get; init; } = string.Empty;
        public bool HasPlanetsResource => !string.IsNullOrEmpty(PlanetsResourceRef);
        public bool CommentsEnabled { get; init; }
    }

    public sealed class EarthSlotItem : INotifyPropertyChanged
    {
        public LevelItem Level { get; init; } = null!;
        public ushort LocationX { get; init; }
        public ushort LocationY { get; init; }
        public bool HasLocation { get; init; }
        public bool IsAdventurePlanet { get; init; }
        public int LevelType { get; init; }
        public bool IsVersus => LevelType == 6; // cwlib LevelType.VERSUS = 6
        public uint BackgroundGuid { get; init; }
        public int GameVersion { get; init; }

        public object? IconSource
        {
            get => field;
            set
            {
                if (!ReferenceEquals(field, value))
                {
                    field = value;
                    OnPropertyChanged(nameof(IconSource));
                }
            }
        }

        public bool IsSelected
        {
            get => field;
            set
            {
                if (field != value)
                {
                    field = value;
                    OnPropertyChanged(nameof(IsSelected));
                }
            }
        }

        public string GameLabel => GameVersion switch
        {
            1 => "LBP1",
            2 => "LBP2",
            3 => "LBP3",
            _ => Level.Game ?? "Unk"
        };

        public string CoordinatesText => HasLocation
            ? $"({LocationX}, {LocationY})"
            : "Unset";

        public string FlagsSummary
        {
            get
            {
                var parts = new List<string>(6);
                if (IsAdventurePlanet) parts.Add("Adventure");
                if (IsVersus) parts.Add("Versus");
                if (Level.IsMmPick) parts.Add("MM Pick");
                if (Level.IsSubLevel) parts.Add("Sub-level");
                if (Level.IsLocked) parts.Add("Locked");
                if (!Level.IsShareable) parts.Add("Unshareable");
                return parts.Count > 0 ? string.Join(" · ", parts) : "Standard Level";
            }
        }

        public string StatsSummary => $"{Level.Plays:N0} plays  ·  {Level.Hearts:N0} ♥  ·  {Level.Yays:N0} yays";

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class CreatorEarthData
    {
        public EarthUserInfo User { get; init; } = new();
        public List<EarthSlotItem> Slots { get; init; } = [];
        public bool HasUserTable { get; init; }
        public bool HasUserLocationColumns { get; init; }
        public bool HasPlanetsColumn { get; init; }
        public bool HasSlotLocationColumns { get; init; }

        public bool HasAnyNonZeroSlotLocation
        {
            get
            {
                foreach (var s in Slots)
                {
                    if (s.HasLocation && (s.LocationX != 0 || s.LocationY != 0))
                        return true;
                }
                return false;
            }
        }
    }
}
