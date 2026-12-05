using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Timberborn.BaseComponentSystem;
using Timberborn.EntitySystem;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace BeaverBuddies.Connect
{
    /**
     * A game that a load replaced, taken apart so that little of it stays in memory.
     *
     * The game's collector scans thread stacks conservatively: a number left on a stack that reads as an address inside
     * the old game keeps the object there, and with it everything that object reaches, which in a game is the whole
     * game, 1.5 GB on a big save. A host keeps an earlier game this way through most sessions, and every collection
     * then takes about twice as long. The stray numbers can't be removed, so the game is made not worth keeping: as a
     * load from a Co-op game starts (see LoadThroughEmptyScene), its singletons and every entity's components are
     * listed, and once the next game is in, every reference each of them holds is set to null. A stray number then
     * keeps one object, or one array: up to 240 MB of a big game where it kept all of it, measured.
     *
     * Only references are let go of. Emptying the old game's big arrays and collections as well freed no more in the
     * same trials, and a list that a mod made, or that outlives a game, may still be in use.
     *
     * The work is done off the main thread, on objects the new game doesn't use: what the new game has too is left
     * alone, and so is any object with a finalizer, which may use its fields. FreeReplacedGames (a Multiplayer
     * setting, on by default) turns it off.
     */
    public class ReplacedGame : RegisteredSingleton, IUpdatableSingleton
    {
        // The game being replaced, from when its replacement's load starts until that game's first update
        private static List<object> _replaced;
        // The game now played's own, until it's listed or the main menu comes: a resync and a guest's reload empty the
        // SingletonManager before their load starts, so it can't be asked there
        private static ReplacedGame _current;

        private readonly ISingletonRepository _singletons;
        private readonly EntityRegistry _entities;
        private bool _looked;

        public ReplacedGame(ISingletonRepository singletons, EntityRegistry entities)
        {
            _singletons = singletons;
            _entities = entities;
            _current = this;
        }

        /** The game now played is about to be replaced by a load: list what it's made of. */
        public static void List()
        {
            _replaced = null;
            ReplacedGame current = _current;
            _current = null;
            if (current == null || !Settings.FreeReplacedGames) return;
            try { current.ListOwn(); }
            catch (Exception e) { Plugin.LogWarning($"Couldn't list the game being replaced: {e.Message}"); }
        }

        /** No game follows the one played or listed (the main menu instead): let it go, as it is. */
        public static void Forget()
        {
            _replaced = null;
            _current = null;
        }

        private void ListOwn()
        {
            var clock = Stopwatch.StartNew();
            var list = new List<object>(_singletons.GetSingletons<object>());
            int singletons = list.Count, entities = 0;
            foreach (EntityComponent entity in _entities._entitiesInInstantiationOrder)
            {
                ComponentCache cache = entity?._componentCache;
                if (cache == null) continue;
                entities++;
                list.Add(cache);
                if (cache._components == null) continue;
                foreach (object part in cache._components) if (part != null) list.Add(part);
            }
            _replaced = list;
            Plugin.Log($"The game being replaced: {singletons} singletons and {list.Count - singletons - entities} components of {entities} entities listed in {clock.ElapsedMilliseconds} ms");
        }

        public void UpdateSingleton()
        {
            if (_looked) return;
            _looked = true;
            List<object> replaced = _replaced;
            _replaced = null;
            if (replaced == null) return;
            // What this game has too (singletons that outlive a game) stays as it is
            var own = new HashSet<object>(_singletons.GetSingletons<object>(), ByReference.Instance);
            new Thread(() => TakeApart(replaced, own)) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal, Name = "BeaverBuddies replaced game" }.Start();
        }

        private static void TakeApart(List<object> replaced, HashSet<object> own)
        {
            try
            {
                var clock = Stopwatch.StartNew();
                var fieldsOf = new Dictionary<Type, FieldInfo[]>();
                int objects = 0, fields = 0, kept = 0, finalizable = 0;
                foreach (object target in replaced)
                {
                    if (own.Contains(target)) { kept++; continue; }
                    Type type = target.GetType();
                    if (!fieldsOf.TryGetValue(type, out FieldInfo[] references)) fieldsOf[type] = references = ReferenceFields(type);
                    if (references == null) { finalizable++; continue; }
                    objects++;
                    foreach (FieldInfo field in references)
                    {
                        try
                        {
                            if (field.GetValue(target) == null) continue;
                            field.SetValue(target, null);
                            fields++;
                        }
                        catch (Exception) { }
                    }
                }
                replaced.Clear();
                replaced.TrimExcess();
                Plugin.Log($"The replaced game taken apart: {fields} references of {objects} objects set to null in {clock.ElapsedMilliseconds} ms; " +
                    $"{kept} objects this game has too and {finalizable} with a finalizer left alone");
            }
            catch (Exception e)
            {
                Plugin.LogWarning($"Taking the replaced game apart stopped: {e.Message}");
            }
        }

        // A type's own reference fields, down to but not into object, UnityEngine.Object and MonoBehaviour; null for a
        // type with a finalizer
        private static FieldInfo[] ReferenceFields(Type type)
        {
            const BindingFlags Own = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            MethodInfo finalizer = type.GetMethod("Finalize", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (finalizer != null && finalizer.DeclaringType != typeof(object)) return null;
            var found = new List<FieldInfo>();
            for (Type at = type; at != null && at != typeof(object) && at != typeof(UnityEngine.Object) && at != typeof(MonoBehaviour); at = at.BaseType)
                found.AddRange(at.GetFields(Own).Where(f => !f.FieldType.IsValueType && !f.FieldType.IsPointer));
            return found.ToArray();
        }

        private sealed class ByReference : IEqualityComparer<object>
        {
            internal static readonly ByReference Instance = new ByReference();
            bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
            int IEqualityComparer<object>.GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }
    }

    /**
     * On an Apple Silicon Mac, the one address a host's network thread keeps pointing at, taken before any game loads.
     *
     * Once a guest has connected, the thread that waits for connections carries a constant of Unity's on its stack
     * (0x5afe5afe, with a 1 above it) which reads as the address 0x15afe5afe, 5.8 GB. On this platform the heap starts a
     * gigabyte or so below that, so the first game loaded lays one of its two terrain arrays (165 MB each) over it, and
     * the collector keeps that array for the rest of the session, whatever ReplacedGame lets go of. An array
     * of bytes of the mod's own, kept for good and laid over the address at the main menu, takes the place: what the
     * stack then keeps is 8 MB that holds nothing. Elsewhere the heap is laid out differently and nothing is done.
     */
    public class StrayAddress : IPostLoadableSingleton
    {
        private const long Address = 0x15afe5afeL;
        private const int Size = 8 << 20;
        private static byte[] _held;
        private static bool _tried;

        public void PostLoad()
        {
            if (_tried || !Settings.FreeReplacedGames || DevTools.HarnessFlags.NoStrayAddress) return;
            _tried = true;
            if (Application.platform != RuntimePlatform.OSXPlayer || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return;
            try { Reserve(); }
            catch (Exception e) { Plugin.LogWarning($"Couldn't reserve the stray address: {e.Message}"); }
        }

        private static void Reserve()
        {
            var spare = new List<byte[]>();
            long first = 0, last = 0;
            // Arrays this big each get a block of their own, laid one after another as the heap grows: 2 GB of them at most
            for (int i = 0; i < 256 && _held == null; i++)
            {
                var block = new byte[Size];
                long at = AddressOf(block);
                if (i == 0) first = at;
                last = at;
                if (at <= Address && Address < at + Size) _held = block;
                else
                {
                    spare.Add(block);
                    // Past it already: something else is there, and nothing to reserve
                    if (at > Address) break;
                }
            }
            int made = spare.Count + (_held == null ? 0 : 1);
            spare.Clear();
            GC.Collect();
            Plugin.Log($"The stray address 0x{Address:x}: {(_held != null ? "reserved" : "not reserved")} after {made} arrays of 8 MB, the first at 0x{first:x}, the last at 0x{last:x}");
        }

        // The collector never moves an object, so the address holds after the fixed block ends
        private static unsafe long AddressOf(byte[] block)
        {
            fixed (byte* start = block) return (long)start;
        }
    }
}
