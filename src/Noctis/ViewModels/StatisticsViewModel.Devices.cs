using CommunityToolkit.Mvvm.ComponentModel;
using Noctis.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

// Discord 12-02 (Mistery, Duckyvictus): the overview and play history of each device alone, or of
// every device the account syncs (the default, what the page always showed). A play knows the
// device that logged it (PlayHistoryEvent.Device: null for this computer); the page's events are
// filtered once, where a refresh loads them (DeviceScan), so every figure, list and the play
// history follow the choice. Plays logged before devices were told apart are this computer's: a
// phone's plays sent here before then included (the log cannot tell them apart).
public partial class StatisticsViewModel
{
    /// <summary>The device pill: All devices, This computer, then each other device by name. Shown
    /// only when plays come from more than one device.</summary>
    public BulkObservableCollection<StatsDeviceOption> DeviceOptions { get; } = new();

    /// <summary>The device whose plays the page shows; null is All devices.</summary>
    private StatsDeviceOption? _device;

    [ObservableProperty] private bool _hasDeviceChoice;

    /// <summary>This computer's sync device ids (a play another computer sent back under one is
    /// this computer's). Tests set it; the app asks the sync service.</summary>
    internal Func<IReadOnlyCollection<string>>? OwnDeviceIds { get; set; }

    private IReadOnlyCollection<string> OwnIds()
    {
        if (OwnDeviceIds is { } own) return own();
        var id = App.Services?.GetService<Services.Sync.ILibrarySyncService>()?.DeviceId;
        return string.IsNullOrEmpty(id) ? Array.Empty<string>() : new[] { id };
    }

    internal void SelectDevice(StatsDeviceOption option)
    {
        var key = option.IsAll ? null : option.Key;
        if (_device?.Key == key || (_device is null && key is null)) return;
        _device = option.IsAll ? null : option;
        foreach (var o in DeviceOptions) o.SetSelected(ReferenceEquals(o, option));
        Refresh();
    }

    /// <summary>The device choice and the snapshot, taken on the UI thread; <see cref="Run"/>
    /// filters off it and lists the devices the log holds.</summary>
    internal sealed class DeviceScan
    {
        private readonly IReadOnlyList<PlayHistoryEvent> _events;
        private readonly HashSet<string?>? _wanted;
        private readonly HashSet<string> _own;
        public readonly IReadOnlyDictionary<string, string> Names;
        public readonly string? SelectedKey;
        /// <summary>After <see cref="Run"/>: the other devices' ids, and whether this computer logged any.</summary>
        public HashSet<string> Others { get; } = new(StringComparer.Ordinal);
        public bool HasOwn { get; private set; }

        public DeviceScan(IReadOnlyList<PlayHistoryEvent> events, StatsDeviceOption? device, IReadOnlyCollection<string> own,
            IReadOnlyDictionary<string, string> names)
        {
            _events = events;
            _own = new HashSet<string>(own, StringComparer.Ordinal);
            _wanted = device?.Devices is { } ids ? new HashSet<string?>(ids) : null;
            Names = names;
            SelectedKey = device?.Key;
        }

        private string? Normal(string? device) => device is null || _own.Contains(device) ? null : device;

        /// <summary>
        /// Names each Play History row's device (lead review 12-05: "see the play history of each
        /// device") when the log holds plays of more than one device and All devices is picked; a
        /// single-computer log, or one device chosen, keeps the rows as they were. After <see cref="Run"/>.
        /// </summary>
        public StatisticsResult Label(StatisticsResult result)
        {
            if (SelectedKey is not null || Others.Count + (HasOwn ? 1 : 0) < 2) return result;
            var here = Loc.T("Stats.DeviceThisComputer");
            var other = Loc.T("Stats.DeviceOther");
            foreach (var row in result.HistoryRows.OfType<StatsPlayRow>())
                row.DeviceText = Normal(row.Device) is not { } id ? here : Names.TryGetValue(id, out var name) ? name : other;
            return result;
        }

        /// <summary>The events the page counts: all of them, or the chosen device's.</summary>
        public IReadOnlyList<PlayHistoryEvent> Run()
        {
            List<PlayHistoryEvent>? shown = _wanted is null ? null : new List<PlayHistoryEvent>();
            foreach (var e in _events)
            {
                var device = Normal(e.Device);
                if (device is null) HasOwn = true;
                else Others.Add(device);
                if (shown is not null && _wanted!.Contains(device)) shown.Add(e);
            }
            return shown ?? _events;
        }
    }

    /// <summary>Called on the UI thread after a refresh: the pill lists the devices the log holds
    /// (devices of one name are one choice), keeping the choice while its device is there.</summary>
    internal void ApplyDevices(DeviceScan scan)
    {
        var options = new List<StatsDeviceOption> { new(this, "", Loc.T("Stats.DeviceAll"), null) };
        var own = new StatsDeviceOption(this, "this", Loc.T("Stats.DeviceThisComputer"), new string?[] { null });
        if (scan.HasOwn) options.Add(own);
        foreach (var group in scan.Others
                     .GroupBy(id => scan.Names.TryGetValue(id, out var n) ? n : Loc.T("Stats.DeviceOther"), StringComparer.CurrentCultureIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
            options.Add(new StatsDeviceOption(this, "d:" + group.Key.ToUpperInvariant(), group.Key, group.Select(id => (string?)id).ToArray()));

        var selected = options.FirstOrDefault(o => o.Key == (scan.SelectedKey ?? ""));
        if (selected is null)
        {
            // The chosen device has no plays any more (all removed): back to All devices.
            selected = options[0];
            if (_device is not null) { _device = null; Refresh(); }
        }
        else if (!selected.IsAll) _device = selected;
        foreach (var o in options) o.SetSelected(ReferenceEquals(o, selected));

        var same = DeviceOptions.Count == options.Count
                   && DeviceOptions.Zip(options).All(p => p.First.Key == p.Second.Key && p.First.Name == p.Second.Name
                                                          && p.First.IsSelected == p.Second.IsSelected);
        if (!same) DeviceOptions.ReplaceAll(options);
        HasDeviceChoice = options.Count > 2;
    }
}

/// <summary>One choice of the Statistics device pill.</summary>
public sealed class StatsDeviceOption : ObservableObject
{
    private readonly StatisticsViewModel _owner;
    private bool _isSelected;

    internal StatsDeviceOption(StatisticsViewModel owner, string key, string name, IReadOnlyList<string?>? devices)
    {
        _owner = owner;
        Key = key;
        Name = name;
        Devices = devices;
    }

    /// <summary>"" All devices, "this" this computer, "d:NAME" another device.</summary>
    public string Key { get; }
    public string Name { get; }
    /// <summary>The device ids it shows (null: this computer); null for All devices.</summary>
    public IReadOnlyList<string?>? Devices { get; }
    public bool IsAll => Devices is null;

    /// <summary>The pill's radio button binds it two-way.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set { if (value) _owner.SelectDevice(this); }
    }

    internal void SetSelected(bool value) => SetProperty(ref _isSelected, value, nameof(IsSelected));

    public override string ToString() => Name;
}
