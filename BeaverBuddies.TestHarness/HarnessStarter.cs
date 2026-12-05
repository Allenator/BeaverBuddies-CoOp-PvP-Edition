using Bindito.Core;
using HarmonyLib;
using System;

namespace BeaverBuddies.DevTools
{
    /**
     * The test harness's start. Its DLL, BeaverBuddies.TestHarness, is only ever installed by a test run, beside
     * BeaverBuddies' own in the mod's folder; the game loads every DLL there before any mod starts, and Plugin.StartMod
     * starts this once BeaverBuddies' own patches are in. Without BB_INSTANCE (the player's own game playing from a
     * Mods folder a run installed into, BB_HOME=$HOME) it does nothing. In a copy the runner started, it reads the
     * switches the runner hands over (lib.sh's bb_open), sets what BeaverBuddies reads of them (HarnessFlags) and
     * applies the harness's patches: under BeaverBuddies' own Harmony ID, so the load shortcuts' checks for other mods'
     * patches see them as the mod's own, as they were when they were in its DLL.
     */
    public class HarnessStarter : IHarnessStarter
    {
        public void Start()
        {
            if (!TestHarness.Active)
            {
                Plugin.Log("The test harness is installed, but this isn't a test copy (no BB_INSTANCE): it stays off");
                return;
            }
            HarnessFlags.Active = true;
            HarnessEvent.Run = TestHarness.RunReplayed;
            // Every tick's line, which the scenarios and their helpers read, unless told to log as a player's game does
            HarnessFlags.EveryTickLogged = Environment.GetEnvironmentVariable("BB_TICKLOG_LIVE") != "1";
            HarnessFlags.FakeBuild = Told("BB_FAKE_BUILD");
            HarnessFlags.JoinCode = Told("BB_RTC_CODE");
            if (double.TryParse(Environment.GetEnvironmentVariable("BB_HITCH_MS"), out double hitchMs)) HarnessFlags.HitchMs = hitchMs;
            if (double.TryParse(Environment.GetEnvironmentVariable("BB_PACE_SECONDS"), out double paceSeconds)) HarnessFlags.PaceSeconds = paceSeconds;
            // BB_NO_STRAY_ADDRESS=1: nothing reserved at the stray address, as on a machine that isn't an Apple Silicon Mac
            HarnessFlags.NoStrayAddress = Environment.GetEnvironmentVariable("BB_NO_STRAY_ADDRESS") == "1";
            // Incremental collection switched on in the runtime as the mod starts (BB_INC_GC=1), for measuring it against
            // the boot.config line that turns it on at the game's start (experiments/inc-gc.sh)
            if (Environment.GetEnvironmentVariable("BB_INC_GC") == "1") IncrementalSwitch.TurnOn();
            // The host's connections over TCP, as the guest's are (see Switches.ClientStream)
            TimberNet.TCPListenerWrapper.Wrap = stream => LossyCloseStream.Wrap(SilentFirstStream.Wrap(stream));
            var harmony = new Harmony(Plugin.ID);
            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(HarnessStarter).Assembly))
            {
                if (type.HasHarmonyAttribute()) harmony.CreateClassProcessor(type).Patch();
            }
            Plugin.Log($"The test harness is on: this copy is {TestHarness.Instance}");
        }

        private static string Told(string name) => Environment.GetEnvironmentVariable(name) is string value && value != "" ? value : null;
    }

    /**
     * Incremental garbage collection turned on while the game runs, through the switch the game's Mono library exports
     * (mono_gc_set_incremental, which Unity's player binds by name), with the time slice the boot.config line
     * gc-max-time-slice=3 gives. An experiment: whether code compiled before the switch records its writes isn't known.
     */
    internal static class IncrementalSwitch
    {
        private const string Mono = "@executable_path/../Frameworks/libmonobdwgc-2.0.dylib";
        [System.Runtime.InteropServices.DllImport(Mono)] private static extern void mono_gc_set_incremental(int on);
        [System.Runtime.InteropServices.DllImport(Mono)] private static extern int mono_gc_is_incremental();
        [System.Runtime.InteropServices.DllImport(Mono)] private static extern void mono_gc_set_max_time_slice_ns(long nanoseconds);
        [System.Runtime.InteropServices.DllImport(Mono)] private static extern long mono_gc_get_max_time_slice_ns();
        [System.Runtime.InteropServices.DllImport(Mono)] private static extern int GC_incremental_protection_needs();

        internal static void TurnOn()
        {
            try
            {
                bool before = (mono_gc_is_incremental() & 0xff) != 0;
                long sliceBefore = mono_gc_get_max_time_slice_ns();
                mono_gc_set_incremental(1);
                mono_gc_set_max_time_slice_ns(3_000_000);
                Plugin.Log($"[Test] incremental switch: runtime {before} -> {(mono_gc_is_incremental() & 0xff) != 0}, " +
                    $"slice {sliceBefore} -> {mono_gc_get_max_time_slice_ns()} ns, page protection {GC_incremental_protection_needs()}, " +
                    $"Unity sees incremental {UnityEngine.Scripting.GarbageCollector.isIncremental}, " +
                    $"slice {UnityEngine.Scripting.GarbageCollector.incrementalTimeSliceNanoseconds} ns, mode {UnityEngine.Scripting.GarbageCollector.GCMode}");
            }
            catch (Exception e)
            {
                Plugin.Log($"[Test] incremental switch failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    // The harness's singleton, at the main menu and in every game, in the copies it drives. The game finds
    // configurators in every DLL it has loaded
    [Context("MainMenu")]
    [Context("Game")]
    public class TestHarnessConfigurator : IConfigurator
    {
        public void Configure(IContainerDefinition containerDefinition)
        {
            if (HarnessFlags.Active) containerDefinition.Bind<TestHarness>().AsSingleton();
        }
    }
}
