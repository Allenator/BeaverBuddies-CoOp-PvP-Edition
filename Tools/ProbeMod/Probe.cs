using Bindito.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Timberborn.CoreUI;
using Timberborn.GameSaveRepositorySystem;
using Timberborn.GameSceneLoading;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace System.Runtime.CompilerServices
{
    // Not in netstandard2.1; the compiler honors it by name
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class SkipLocalsInitAttribute : Attribute { }
}

namespace BBProbe
{
    // At the main menu and in every game, in a copy the test runner started (BB_INSTANCE set): nothing otherwise
    [Context("MainMenu")]
    [Context("Game")]
    public class ProbeConfigurator : IConfigurator
    {
        public void Configure(IContainerDefinition containerDefinition)
        {
            if (Probe.Active) containerDefinition.Bind<Probe>().AsSingleton();
        }
    }

    /**
     * The few test harness commands a reload measurement needs, with the harness's names and log lines, so the same
     * scenario drives either: read from the same command file, each logged as "[Test] <command>" and answered as
     * "[Test] <command>: ...". Holds nothing past its scene but weak references.
     */
    public class Probe : ILoadableSingleton, IUpdatableSingleton
    {
        public static readonly string Instance = Environment.GetEnvironmentVariable("BB_INSTANCE");
        public static bool Active => !string.IsNullOrEmpty(Instance);
        private static string Flag => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "Library", "Caches", "BeaverBuddies-test-" + Instance);
        // A weak reference to each game's event bus, as the harness's scenes keeps them
        private static readonly List<WeakReference> SceneBuses = new List<WeakReference>();

        private readonly IContainer _container;
        private float _nextPoll;

        public Probe(IContainer container)
        {
            _container = container;
        }

        private T Get<T>() => _container.GetInstance<T>();

        private class Runner : MonoBehaviour { }
        private static Runner _runner;
        private static int _hops;

        private static System.Collections.IEnumerator Through(GameSceneLoader loader, SaveReference save, string steps)
        {
            Debug.Log($"[Test] loading through steps '{steps}'");
            if (steps.Contains("u"))
            {
                var game = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                var empty = UnityEngine.SceneManagement.SceneManager.CreateScene($"BBProbe between games {++_hops}");
                UnityEngine.SceneManagement.SceneManager.SetActiveScene(empty);
                yield return UnityEngine.SceneManagement.SceneManager.UnloadSceneAsync(game);
            }
            if (steps.Contains("a")) yield return Resources.UnloadUnusedAssets();
            if (steps.Contains("g")) GC.Collect();
            yield return null;
            loader.StartSaveGame(save);
        }

        // flushfinalizer's objects: each runs a recursion on the finalizer thread
        private class DeepFinalizer
        {
            public static int Ran;
            ~DeepFinalizer()
            {
                Paint(100);
                System.Threading.Interlocked.Increment(ref Ran);
            }
        }

        // stackfill's recursion: frames with room in them for the runtime to fill, and nothing written there but a sum
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static long Paint(int depth)
        {
            long a = depth, b = depth * 3, c = depth * 7, d = depth * 11;
            return depth <= 0 ? a + b + c + d : Paint(depth - 1) + a + b + c + d;
        }

        // Stack memory as the frames before left it: not zeroed, as a method that skips the zeroing of its locals gets it
        [System.Runtime.CompilerServices.SkipLocalsInit]
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static unsafe int FilledBytes()
        {
            byte* p = stackalloc byte[4096];
            int n = 0;
            for (int i = 0; i < 4096; i++) if (p[i] == 0x2a) n++;
            return n;
        }

        // This scene's event bus, or null where there is none to get (the main menu, if it binds none)
        private EventBus CurrentBus()
        {
            try { return Get<EventBus>(); }
            catch (Exception) { return null; }
        }

        // Said at the main menu and in each game, for a runner to wait on: the game's own lines don't say a scene is up
        public void Load() => Debug.Log("[Test] probe ready");

        // unloadassets' run of Resources.UnloadUnusedAssets, until it's done
        private AsyncOperation _unloading;

        public void UpdateSingleton()
        {
            if (_unloading != null && _unloading.isDone)
            {
                _unloading = null;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Debug.Log($"[Test] unloadassets: done ({GC.CollectionCount(0)} collections)");
            }
            if (Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + 0.05f;
            if (!File.Exists(Flag)) return;
            string[] lines = File.ReadAllLines(Flag);
            File.Delete(Flag);
            foreach (string line in lines)
            {
                string[] a = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (a.Length == 0) continue;
                Debug.Log($"[Test] {line}");
                try { Run(a); }
                catch (Exception e) { Debug.Log($"[Test] {a[0]} failed: {e.Message}"); }
            }
        }

        private void Run(string[] a)
        {
            switch (a[0])
            {
                case "loadsave":
                {
                    // loadsave Settlement|Save name: loaded alone, as the Load game screen loads it
                    string[] names = string.Join(" ", a.Skip(1)).Split('|');
                    var saves = Get<GameSaveRepository>();
                    var settlement = new SettlementReference(names[0], saves.DefaultSaveDirectory);
                    var save = new SaveReference(names[1], settlement);
                    // loadsave Settlement|Save name|hop:<steps>: from a game, some of the steps of BeaverBuddies' load through
                    // an empty scene first, then the load: u the game's scene unloaded into an empty one, a Unity's unused
                    // assets unloaded, g the heap collected, f only a frame waited. Which of them lets the replaced game go
                    if (names.Length > 2 && names[2].StartsWith("hop:"))
                    {
                        if (_runner == null)
                        {
                            var holder = new GameObject("BBProbe runner");
                            UnityEngine.Object.DontDestroyOnLoad(holder);
                            _runner = holder.AddComponent<Runner>();
                        }
                        _runner.StartCoroutine(Through(Get<GameSceneLoader>(), save, names[2].Substring(4)));
                        break;
                    }
                    Get<GameSceneLoader>().StartSaveGame(save);
                    break;
                }
                case "exitmenu":
                    // Back to the main menu, without the exit save
                    Get<Timberborn.MainMenuSceneLoading.MainMenuSceneLoader>().OpenMainMenu();
                    break;
                case "dismiss":
                {
                    // OK on every dialog showing
                    var stack = Get<PanelStack>();
                    for (int i = 0; i < 5 && stack._stack.Count > 0 && stack._stack.Peek().PanelController is DialogBox box; i++) box.OnUIConfirmed();
                    break;
                }
                case "speedkey":
                    Get<Timberborn.TimeSystem.SpeedManager>().ChangeSpeed(float.Parse(a[1], CultureInfo.InvariantCulture));
                    break;
                case "heap":
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Debug.Log($"[Test] heap: collected {GC.GetTotalMemory(true) >> 20} MB, Mono used {UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() >> 20} MB of {UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() >> 20} MB, {GC.CollectionCount(0)} collections");
                    break;
                case "scenes":
                {
                    // scenes deep: five rounds of collecting and finalizing first, as the harness's. At the main menu, with no
                    // event bus of a game, every game seen so far counts as earlier
                    var bus = CurrentBus();
                    if (bus != null && !SceneBuses.Any(w => ReferenceEquals(w.Target, bus))) SceneBuses.Add(new WeakReference(bus));
                    bus = null;
                    for (int round = a.Length > 1 && a[1] == "deep" ? 5 : 1; round > 0; round--)
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                    }
                    GC.Collect();
                    var current = CurrentBus();
                    int earlier = SceneBuses.Count(w => !ReferenceEquals(w.Target, current));
                    int alive = SceneBuses.Count(w => w.IsAlive && !ReferenceEquals(w.Target, current));
                    var which = SceneBuses.Select((w, i) => (w, i)).Where(p => p.w.IsAlive && !ReferenceEquals(p.w.Target, current)).Select(p => p.i + 1);
                    Debug.Log($"[Test] scenes: {alive} of {earlier} earlier games alive [alive: {string.Join(" ", which)}] ({GC.CollectionCount(0)} collections)");
                    break;
                }
                case "stackfill":
                    // Whether MONO_DEBUG=init-stacks takes effect here: frames painted by a recursion, then the bytes of
                    // 0x2a (the runtime's fill) in unzeroed stack memory below them, out of 4096. In the thousands when every
                    // frame is filled as it's entered; a few by chance otherwise
                    Paint(32);
                    Debug.Log($"[Test] stackfill: {FilledBytes()} of 4096 bytes are 0x2a, process {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
                    break;
                case "flushpool":
                {
                    // Work on the thread pool's threads, every one of them, each a deep recursion over its own stack, so a
                    // thread that sat idle since the last load has its stack written over; answered once it's all done
                    const int items = 64;
                    using var done = new System.Threading.CountdownEvent(items);
                    for (int i = 0; i < items; i++)
                        System.Threading.ThreadPool.QueueUserWorkItem(_ => { Paint(400); System.Threading.Thread.Sleep(20); done.Signal(); });
                    bool all = done.Wait(30000);
                    System.Threading.ThreadPool.GetMinThreads(out int workers, out _);
                    Debug.Log($"[Test] flushpool: {(all ? "done" : "timed out")}, {items} items, min worker threads {workers}");
                    break;
                }
                case "flushfinalizer":
                {
                    // The finalizer thread run deep: objects whose finalizers recurse, collected and finalized
                    for (int i = 0; i < 10000; i++) new DeepFinalizer();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Debug.Log($"[Test] flushfinalizer: done, {DeepFinalizer.Ran} finalizers run");
                    break;
                }
                case "unloadassets":
                    // What a scene load does after loading its scene, from a frame of its own: Unity's unloading of the assets
                    // nothing uses, then full collections (answered once it's done)
                    _unloading = Resources.UnloadUnusedAssets();
                    break;
                default:
                    Debug.Log($"[Test] {a[0]}: not a probe command");
                    break;
            }
        }
    }
}
