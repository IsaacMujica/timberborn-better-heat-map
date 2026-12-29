using System;
using System.Linq;
using Bindito.Core;
using HarmonyLib;
using Timberborn.ModManagerScene;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("TimberbornCityHeatMap.ModSettings")]

namespace TimberbornCityHeatMap
{
    public sealed class CityHeatMapModStarter : IModStarter
    {
        internal const string HarmonyId = "LocalAI.TimberbornCityHeatMap";
        internal static string ModPath { get; private set; }

        public void StartMod(IModEnvironment environment)
        {
            ModPath = environment.ModPath;
            Log.Sink = message => UnityEngine.Debug.Log(message);
            var harmony = new Harmony(HarmonyId);
            // All our hooks are recorder hooks: they exist only while their switch is on, so off costs no call at all.
            Patches = new PatchSwitch(() => Patch(harmony, WalkHooks), () =>
            {
                Recorder.FlushAll();
                Unpatch(harmony, WalkHooks);
                Log.Info("Record movement off: recorder hooks removed.");
            });
            RidePatches = new PatchSwitch(() => { Patch(harmony, RideHooks); Recorder.ClearRides(); }, () =>
            {
                Recorder.FlushAll();
                Unpatch(harmony, RideHooks);
                // Rides now count as walking until the hooks are back.
                Recorder.ClearRides();
                Log.Info("Ziplines and tubeways off: ride hooks removed.");
            });
            HookPlan.Apply(Patches, RidePatches);
            HeatSettings.Changed += () => HookPlan.Apply(Patches, RidePatches);
        }

        internal static PatchSwitch Patches { get; private set; }
        internal static PatchSwitch RidePatches { get; private set; }
        private static readonly Type[] WalkHooks = { typeof(MoveAlongPathPatch) };
        private static readonly Type[] RideHooks = { typeof(ZiplineStatePatch), typeof(ZiplineEnterPatch), typeof(TubeEnterPatch), typeof(TubeExitPatch) };

        private static void Patch(Harmony harmony, Type[] hooks)
        {
            // One class at a time: missing optional tube targets must not stop the recorder.
            foreach (var type in hooks)
            {
                try { harmony.CreateClassProcessor(type).Patch(); }
                catch (Exception e) { UnityEngine.Debug.LogError("[CityHeatMap] Patch " + type.Name + " failed. " + e); }
            }
        }

        private static void Unpatch(Harmony harmony, Type[] hooks)
        {
            // Only our own patches from these classes: other mods' patches on the same methods stay.
            foreach (var method in new System.Collections.Generic.List<System.Reflection.MethodBase>(harmony.GetPatchedMethods()))
            {
                try
                {
                    var info = Harmony.GetPatchInfo(method);
                    if (info == null) continue;
                    foreach (var patch in new System.Collections.Generic.List<HarmonyLib.Patch>(info.Prefixes.Concat(info.Postfixes)))
                        if (patch.owner == HarmonyId && Array.IndexOf(hooks, patch.PatchMethod.DeclaringType) >= 0)
                            harmony.Unpatch(method, patch.PatchMethod);
                }
                catch (Exception e) { UnityEngine.Debug.LogError("[CityHeatMap] Unpatch " + method.Name + " failed. " + e); }
            }
        }
    }

    [Context("Game")]
    public sealed class CityHeatMapConfigurator : Configurator
    {
        protected override void Configure()
        {
            Bind<HeatMapService>().AsSingleton();
            Bind<HeatMapPanel>().AsSingleton();
            Bind<HeatOverlay>().AsSingleton();
            Bind<CoverageService>().AsSingleton();
            Bind<TravelService>().AsSingleton();
            Bind<BetterMapsLink>().AsSingleton();
            Bind<CharacterTracker>().AsSingleton();
            Bind<TrackingWindow>().AsSingleton();
            Bind<TrackingFragment>().AsSingleton();
            Bind<CityWindow>().AsSingleton();
            MultiBind<Timberborn.EntityPanelSystem.EntityPanelModule>().ToProvider<TrackingPanelModule>().AsSingleton();
            OptionalModSettings.Install(Install);
        }
    }

    // Adds the tracking fragment to beaver and bot selection windows.
    internal sealed class TrackingPanelModule : IProvider<Timberborn.EntityPanelSystem.EntityPanelModule>
    {
        private readonly TrackingFragment _fragment;
        public TrackingPanelModule(TrackingFragment fragment) => _fragment = fragment;

        public Timberborn.EntityPanelSystem.EntityPanelModule Get()
        {
            var builder = new Timberborn.EntityPanelSystem.EntityPanelModule.Builder();
            builder.AddMiddleFragment(_fragment);
            return builder.Build();
        }
    }

    // Shows the Mod Settings page in the main menu too.
    [Context("MainMenu")]
    public sealed class CityHeatMapMainMenuConfigurator : Configurator
    {
        protected override void Configure() => OptionalModSettings.Install(Install);
    }

    // Mod Settings (eMka) is optional. Its page lives in a separate assembly shipped as .bin, so the
    // game's mod loader never scans it (missing references there would stop the game at startup).
    internal static class OptionalModSettings
    {
        private const string File = "TimberbornCityHeatMap.ModSettings.bin";
        private const string ConfiguratorType = "TimberbornCityHeatMap.ModSettingsIntegration.CityHeatMapModSettingsConfigurator";
        private static System.Reflection.Assembly _assembly;
        private static bool _tried;

        internal static void Install(Action<IConfigurator> install)
        {
            try
            {
                var assembly = Load();
                if (assembly != null) install((IConfigurator)Activator.CreateInstance(assembly.GetType(ConfiguratorType, true)));
            }
            catch (Exception e)
            {
                Log.Warning("Mod Settings page unavailable; default options are used. " + e);
            }
        }

        private static System.Reflection.Assembly Load()
        {
            if (_tried) return _assembly;
            _tried = true;
            var present = false;
            foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                if (loaded.GetName().Name == "ModSettings.Common") { present = true; break; }
            if (!present)
            {
                Log.Info("Mod Settings not loaded: default options.");
                return null;
            }
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
            {
                var name = new System.Reflection.AssemblyName(args.Name).Name;
                foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                    if (loaded.GetName().Name == name) return loaded;
                return null;
            };
            var path = System.IO.Path.Combine(CityHeatMapModStarter.ModPath ?? string.Empty, File);
            _assembly = System.Reflection.Assembly.Load(System.IO.File.ReadAllBytes(path));
            return _assembly;
        }
    }
}
