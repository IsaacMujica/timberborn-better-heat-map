using Bindito.Core;
using ModSettings.Common;
using ModSettings.Core;
using Timberborn.Modding;
using Timberborn.SettingsSystem;

namespace TimberbornCityHeatMap.ModSettingsIntegration
{
    // Loaded by OptionalModSettings only when Mod Settings is installed (never scanned by the game).
    public sealed class CityHeatMapModSettingsConfigurator : Configurator
    {
        protected override void Configure() => Bind<CityHeatMapModSettings>().AsSingleton();
    }

    public sealed class CityHeatMapModSettings : ModSettingsOwner
    {
        public CityHeatMapModSettings(ISettings settings, ModSettingsOwnerRegistry registry, ModRepository repository)
            : base(settings, registry, repository)
        {
        }

        protected override string ModId => "LocalAI.TimberbornCityHeatMap";
        public override ModSettingsContext ChangeableOn => ModSettingsContext.All;

        public ModSetting<bool> RecordMovement { get; } = new ModSetting<bool>(true, Describe("RecordMovement"));
        // One switch per measure, in Measure order after Record movement; greyed out while a measure it needs is off.
        public ModSetting<bool> Live { get; } = Switch(Measure.Live);
        public ModSetting<bool> Rides { get; } = Switch(Measure.Rides);
        public ModSetting<bool> Slow { get; } = Switch(Measure.Slow);
        public ModSetting<bool> Roads { get; } = Switch(Measure.Roads);
        public ModSetting<bool> Tasks { get; } = Switch(Measure.Tasks);
        public ModSetting<bool> Tracking { get; } = Switch(Measure.Tracking);
        public ModSetting<bool> NeedTrips { get; } = Switch(Measure.NeedTrips);
        public ModSetting<bool> CityTips { get; } = Switch(Measure.CityTips);
        public ModSetting<bool> Coverage { get; } = Switch(Measure.Coverage);
        public ModSetting<bool> Walking { get; } = Switch(Measure.Walking);
        public ModSetting<bool> Background { get; } = Switch(Measure.Background);
        public ModSetting<bool> BackgroundCheck { get; } = Switch(Measure.BackgroundCheck);
        public ModSetting<bool> ReuseCopy { get; } = Switch(Measure.ReuseCopy);
        public RangeIntModSetting DecayHalfLife { get; } = new RangeIntModSetting(0, 0, 240, Describe("DecayHalfLife"));
        public RangeIntModSetting TileOpacity { get; } = new RangeIntModSetting(60, 10, 100, Describe("TileOpacity"));

        private static ModSettingDescriptor Describe(string name) =>
            ModSettingDescriptor.CreateLocalized("CityHeatMap.Setting" + name).SetLocalizedTooltip("CityHeatMap.Setting" + name + "Tooltip");

        private static ModSetting<bool> Switch(Measure m) => new ModSetting<bool>(true,
            ModSettingDescriptor.CreateLocalized("CityHeatMap.Measure." + m).SetLocalizedTooltip("CityHeatMap.Measure." + m + "Tooltip")
                .SetEnableCondition(() => HeatSettings.CanChange(m)));

        // Same order as Measure; index 0 (Record movement) is RecordMovement.
        private ModSetting<bool>[] Switches => new[] { RecordMovement, Live, Rides, Slow, Roads, Tasks, Tracking, NeedTrips, CityTips, Coverage, Walking, Background, BackgroundCheck, ReuseCopy };

        protected override void OnAfterLoad()
        {
            Apply();
            foreach (var s in Switches) s.ValueChanged += (_, _) => Apply();
            DecayHalfLife.ValueChanged += (_, _) => Apply();
            TileOpacity.ValueChanged += (_, _) => Apply();
            // Panel toggles write back here so Mod Settings stores them. One owner per scene: the newest one syncs.
            if (_sync != null) HeatSettings.PanelToggled -= _sync;
            _sync = () =>
            {
                // Each SetValue raises ValueChanged; applying half-synced values would flip other switches back.
                _syncing = true;
                try
                {
                    var set = HeatSettings.Measures();
                    var switches = Switches;
                    for (var i = 0; i < switches.Length; i++) switches[i].SetValue(set[i]);
                    DecayHalfLife.SetValue(HeatSettings.DecayHalfLifeHours);
                }
                finally { _syncing = false; }
            };
            HeatSettings.PanelToggled += _sync;
        }

        private static System.Action _sync;
        private static bool _syncing;

        private void Apply()
        {
            if (_syncing) return;
            var switches = Switches;
            var measures = new bool[switches.Length];
            for (var i = 0; i < switches.Length; i++) measures[i] = switches[i].Value;
            HeatSettings.Set(RecordMovement.Value, DecayHalfLife.Value, TileOpacity.Value, measures: measures);
        }
    }
}
