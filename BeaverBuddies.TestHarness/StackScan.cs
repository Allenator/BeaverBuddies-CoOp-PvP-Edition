using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BeaverBuddies.DevTools
{
    /**
     * The objects the main thread's stack points into, as the collector (Boehm, scanning stacks conservatively) may see
     * them: every word from the caller's frame up to the stack's base that lands inside an object of the managed heap
     * (GC_base), whether a frame still uses it or it's left from one long gone. The stackscan command walks from these
     * alone to a game left alive (see TestHarness's HeapWalk), which no static field or live object reaches. Words
     * pointing inside an object count, which the collector may not take for pointers: this finds candidates, and the
     * walk says which of them lead to the game.
     */
    /**
     * BB_SLOT_WATCH=1: every 50 ms, the words in the slots where stale words into a replaced game sit (so many bytes
     * below each thread's stack base: the thread pool's workers' 1,768, 3,280 and 3,672, the game's Parallelizer
     * workers' 2,312) read on every thread, and each change kept with its time and the type of the object the new word
     * points into; and when each thread last moved its stack pointer (ran). stackfreeall says, for each word it finds
     * into the first game, when its slot was last written and with what, and whether the thread ran since: which of the
     * lobby's work left it, and that later work didn't write over it. The words read live only in a method of their own,
     * gone with its frame, and the history only in arrays of numbers, which the collector never scans, so the watcher
     * holds nothing of what it reads.
     */
    static class SlotWatch
    {
        public static readonly long[] Offsets = { 1768, 2312, 3280, 3672 };
        public static readonly bool On = Environment.GetEnvironmentVariable("BB_SLOT_WATCH") == "1";
        private const int Keep = 10;

        private sealed class Slot
        {
            public readonly long[] Times = new long[Keep];
            public readonly long[] Values = new long[Keep];
            public readonly string[] Types = new string[Keep];
            public int Count;
        }

        private static readonly Dictionary<(uint, long), Slot> Slots = new Dictionary<(uint, long), Slot>();
        private static readonly Dictionary<uint, long[]> Moved = new Dictionary<uint, long[]>();
        private static readonly object Lock = new object();
        private static bool _started;

        public static void Start()
        {
            if (!On || _started) return;
            _started = true;
            new System.Threading.Thread(Loop) { IsBackground = true, Name = "BB slot watch" }.Start();
            Plugin.Log("[Test] slot watch: started");
        }

        private static void Loop()
        {
            while (true)
            {
                try { Sample(); } catch (Exception) { }
                Scrub(4);
                System.Threading.Thread.Sleep(50);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Sample()
        {
            long now = DateTime.Now.Ticks;
            foreach (var (name, from, top, thread) in StackScan.OtherThreads())
            {
                lock (Lock)
                {
                    // [0] the stack pointer last seen, [1] when it last changed
                    if (!Moved.TryGetValue(thread, out var moved)) Moved[thread] = moved = new long[2];
                    if (moved[0] != from) { moved[0] = from; moved[1] = now; }
                }
                foreach (long offset in Offsets)
                {
                    long at = top - offset;
                    if (at < from || !StackScan.ReadWord(at, out long word)) continue;
                    Slot slot;
                    lock (Lock) { if (!Slots.TryGetValue((thread, offset), out slot)) Slots[(thread, offset)] = slot = new Slot(); }
                    if (slot.Count > 0 && slot.Values[(slot.Count - 1) % Keep] == word) continue;
                    string type = StackScan.TypeInto(word);
                    // Who wrote it: the thread's frames, held still for a moment, for the pool's workers' slots taking an
                    // object (theirs change a few times a session; the Parallelizer's, all the time)
                    if (type != null && offset != 2312 && name.StartsWith("Thread Pool Worker"))
                    {
                        var frames = StackScan.Backtrace(thread, top, 48);
                        var named = new List<string>();
                        foreach (long frame in frames)
                        {
                            string what = StackScan.NameCode(frame);
                            if (named.Count == 0 || named[named.Count - 1] != what) named.Add(what);
                        }
                        type += " written in: " + string.Join(" < ", named.Take(18));
                    }
                    int i = slot.Count % Keep;
                    slot.Times[i] = now;
                    slot.Values[i] = word;
                    slot.Types[i] = type;
                    slot.Count++;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Scrub(int depth)
        {
            Span<byte> block = stackalloc byte[16384];
            block.Clear();
            return depth <= 0 ? block[0] : Scrub(depth - 1) + block[1];
        }

        private static string Clock(long ticks) => new DateTime(ticks).ToString("HH-mm-ss.ff");

        /** A slot's last changes, newest first, and when its thread last ran. */
        public static string History(uint thread, long offset)
        {
            if (!On) return "";
            lock (Lock)
            {
                if (!Slots.TryGetValue((thread, offset), out var slot) || slot.Count == 0) return " [slot never seen]";
                var changes = new List<string>();
                for (int n = slot.Count - 1; n >= Math.Max(0, slot.Count - 4); n--)
                {
                    int i = n % Keep;
                    changes.Add($"{Clock(slot.Times[i])} {slot.Types[i] ?? "not an object"}");
                }
                string ran = Moved.TryGetValue(thread, out var moved) ? Clock(moved[1]) : "?";
                return $" [slot written {slot.Count} times; last: {string.Join(", ", changes)}; the thread last ran {ran}]";
            }
        }
    }

    static class StackScan
    {
        private const string Mono = "@executable_path/../Frameworks/libmonobdwgc-2.0.dylib";

        [DllImport(Mono)] private static extern IntPtr GC_base(IntPtr pointer);
        [DllImport(Mono)] private static extern int GC_is_heap_ptr(IntPtr pointer);
        // The runtime's handles as the managed GCHandle holds them: a pointer each (the _v2 calls), not the old 32-bit ids
        [DllImport(Mono)] private static extern IntPtr mono_gchandle_new_v2(IntPtr obj, bool pinned);
        [DllImport(Mono)] private static extern IntPtr mono_gchandle_get_target_v2(IntPtr handle);
        [DllImport(Mono)] private static extern void mono_gchandle_free_v2(IntPtr handle);
        [DllImport(Mono)] private static extern IntPtr mono_class_get_name(IntPtr klass);
        [DllImport(Mono)] private static extern IntPtr mono_class_get_namespace(IntPtr klass);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern uint task_self_trap();
        [DllImport("/usr/lib/libSystem.dylib")] private static extern int vm_read_overwrite(uint task, ulong address, ulong size, ulong data, out ulong read);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern IntPtr pthread_self();
        [DllImport("/usr/lib/libSystem.dylib")] private static extern IntPtr pthread_get_stackaddr_np(IntPtr thread);

        /**
         * The managed objects the main thread's stack points into, each named by where it is (bytes above the caller's
         * frame) and its type, and a line saying how many words there were, how many land in the heap, and the types
         * most pointed at. Only the start of each block found is turned into a reference, and only once a block's first
         * word leads to a class outside the heap; and only if turning a pointer into a reference is shown to give back
         * the object itself, on an object of its own, first. Otherwise the line alone.
         */
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static unsafe List<(string Name, object Value)> MainThreadObjects(out string summary)
        {
            long marker = 0;
            long from = ((long)&marker) & ~7L;
            long top = (long)pthread_get_stackaddr_np(pthread_self());
            var bases = new Dictionary<long, long>();
            long words = 0, inHeap = 0;
            for (long at = from; at < top; at += 8)
            {
                words++;
                long word = *(long*)at;
                if (word < 0x100000000L) continue;
                IntPtr start = GC_base((IntPtr)word);
                if (start == IntPtr.Zero) continue;
                inHeap++;
                if (!bases.ContainsKey((long)start)) bases[(long)start] = at;
            }
            bool convert = ConvertsBack();
            var found = new List<(string, object)>();
            var types = new Dictionary<string, int>();
            int skipped = 0;
            foreach (var pair in bases)
            {
                string type = TypeAt((IntPtr)pair.Key);
                if (type == null) { skipped++; continue; }
                types[type] = types.TryGetValue(type, out int n) ? n + 1 : 1;
                if (!convert) continue;
                object value = FromAddress((IntPtr)pair.Key);
                if (value != null) found.Add(($"(main thread's stack at 0x{pair.Value:x}, {pair.Value - from} bytes up: {type})", value));
            }
            summary = $"{words} words from the frame to the base ({top - from} bytes), {inHeap} into the heap, {bases.Count} objects, " +
                $"{skipped} of them not managed objects, {(convert ? "walked from" : "not walked from: a pointer doesn't convert back")}; " +
                "the types: " + string.Join(", ", types.OrderByDescending(t => t.Value).Take(25).Select(t => $"{t.Key} {t.Value}"));
            return found;
        }

        /**
         * The managed objects the main thread's stack points at, from the caller's frame up to the stack's base: each with
         * the address of the word that points at it (the first, lowest one), for stackzero to write over. No walk: quick
         * enough for every frame.
         */
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static unsafe List<(long Address, object Value)> MainThreadPointees(long above = 0)
        {
            long marker = 0;
            // From the caller's frame, or from a frame above it the caller names
            long from = (above != 0 ? above : (long)&marker) & ~7L;
            long top = (long)pthread_get_stackaddr_np(pthread_self());
            var found = new List<(long, object)>();
            var seen = new HashSet<long>();
            if (!ConvertsBack()) return found;
            for (long at = from; at < top; at += 8)
            {
                long word = *(long*)at;
                if (word < 0x100000000L) continue;
                IntPtr start = GC_base((IntPtr)word);
                if (start == IntPtr.Zero || !seen.Add((long)start)) continue;
                if (TypeAt(start) == null) continue;
                object value = FromAddress(start);
                if (value != null) found.Add((at, value));
            }
            return found;
        }

        [DllImport("/usr/lib/libSystem.dylib")] private static extern int task_threads(uint task, out IntPtr threads, out uint count);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern int thread_get_state(uint thread, int flavor, uint[] state, ref uint count);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern IntPtr pthread_from_mach_thread_np(uint thread);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern IntPtr pthread_get_stacksize_np(IntPtr thread);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern int pthread_getname_np(IntPtr thread, byte[] name, IntPtr length);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern uint mach_thread_self();

        /**
         * Every thread of the process but this one: its name, and the stack from its stack pointer, as the kernel has it,
         * up to its stack's base. ARM64 only (the state's flavor and layout are ARM64's): an empty list elsewhere.
         */
        public static List<(string Name, long From, long Top, uint Thread)> OtherThreads()
        {
            var found = new List<(string, long, long, uint)>();
            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return found;
            if (_task == 0) _task = task_self_trap();
            if (task_threads(_task, out IntPtr list, out uint count) != 0) return found;
            uint self = mach_thread_self();
            for (int i = 0; i < count; i++)
            {
                uint thread = (uint)Marshal.ReadInt32(list, i * 4);
                if (thread == self) continue;
                // ARM_THREAD_STATE64 (flavor 6): x0 to x28, fp, lr, sp, pc, cpsr, 68 words of 32 bits; sp is the 32nd 64-bit word
                var state = new uint[68];
                uint words = 68;
                if (thread_get_state(thread, 6, state, ref words) != 0) continue;
                long sp = (long)state[62] | ((long)state[63] << 32);
                IntPtr pthread = pthread_from_mach_thread_np(thread);
                if (pthread == IntPtr.Zero) continue;
                long top = (long)pthread_get_stackaddr_np(pthread);
                long size = (long)pthread_get_stacksize_np(pthread);
                if (sp <= top - size || sp >= top) continue;
                var name = new byte[64];
                pthread_getname_np(pthread, name, (IntPtr)name.Length);
                string text = System.Text.Encoding.UTF8.GetString(name).TrimEnd('\0');
                found.Add((string.IsNullOrEmpty(text) ? $"thread {thread}" : text, sp & ~7L, top, thread));
            }
            return found;
        }

        [DllImport("/usr/lib/libSystem.dylib")] private static extern int thread_suspend(uint thread);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern int thread_resume(uint thread);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern int thread_set_state(uint thread, int flavor, uint[] state, uint count);

        // A thread's general registers x0 to x28, fp and lr (31 words), read while it's held still, then let go at once:
        // nothing calls the runtime while it's held, as it may hold the runtime's locks
        private static long[] Registers(uint thread)
        {
            var state = new uint[68];
            uint words = 68;
            if (thread_suspend(thread) != 0) return null;
            int got = thread_get_state(thread, 6, state, ref words);
            thread_resume(thread);
            if (got != 0) return null;
            var registers = new long[31];
            for (int i = 0; i < 31; i++) registers[i] = (long)state[2 * i] | ((long)state[2 * i + 1] << 32);
            return registers;
        }

        /** The managed objects another thread's registers point at, each with the register and the word in it. ARM64. */
        public static List<(int Register, long Word, object Value)> RegisterPointees(uint thread)
        {
            var found = new List<(int, long, object)>();
            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64 || !ConvertsBack()) return found;
            long[] registers = Registers(thread);
            if (registers == null) return found;
            for (int i = 0; i < registers.Length; i++)
            {
                if (registers[i] < 0x100000000L) continue;
                IntPtr start = GC_base((IntPtr)registers[i]);
                if (start == IntPtr.Zero || TypeAt(start) == null) continue;
                object value = FromAddress(start);
                if (value != null) found.Add((i, registers[i], value));
            }
            return found;
        }

        /**
         * A register of another thread set to zero, only if it still holds the word it was seen with: the thread held
         * still meanwhile, and nothing else called. Whether it was.
         */
        public static bool ZeroRegister(uint thread, int register, long word)
        {
            var state = new uint[68];
            uint words = 68;
            if (thread_suspend(thread) != 0) return false;
            bool zeroed = false;
            if (thread_get_state(thread, 6, state, ref words) == 0
                && ((long)state[2 * register] | ((long)state[2 * register + 1] << 32)) == word)
            {
                state[2 * register] = 0;
                state[2 * register + 1] = 0;
                zeroed = thread_set_state(thread, 6, state, 68) == 0;
            }
            thread_resume(thread);
            return zeroed;
        }

        /**
         * The managed objects a stack range points at (another thread's, read through the kernel as it may change), each
         * with the address of the word pointing at it.
         */
        public static List<(long Address, object Value)> PointeesIn(long from, long top)
        {
            var found = new List<(long, object)>();
            var seen = new HashSet<long>();
            if (!ConvertsBack()) return found;
            for (long at = from; at < top; at += 8)
            {
                if (!TryRead(at, out long word) || word < 0x100000000L) continue;
                IntPtr start = GC_base((IntPtr)word);
                if (start == IntPtr.Zero || !seen.Add((long)start)) continue;
                if (TypeAt(start) == null) continue;
                object value = FromAddress(start);
                if (value != null) found.Add((at, value));
            }
            return found;
        }

        [DllImport(Mono)] private static extern void GC_print_static_roots();
        [DllImport("/usr/lib/libSystem.dylib")] private static extern IntPtr dlsym(IntPtr handle, string name);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern int dladdr(IntPtr address, out DlInfo info);

        [StructLayout(LayoutKind.Sequential)]
        private struct DlInfo
        {
            public IntPtr FileName, FileBase, SymbolName, SymbolAddress;
        }

        /**
         * The collector's static roots, the ranges it scans besides stacks and the heap: printed by the collector into its
         * own log (GC_LOG_FILE, which a copy must have been given) and read back from there. Each with whether the
         * collector registers libraries' data itself (GC_no_dls off), in the line said of them.
         */
        public static List<(long From, long To)> StaticRoots(out string said)
        {
            var roots = new List<(long, long)>();
            string log = Environment.GetEnvironmentVariable("GC_LOG_FILE");
            IntPtr noDls = dlsym((IntPtr)(-2), "GC_no_dls");
            said = $"GC_no_dls {(noDls == IntPtr.Zero ? "?" : Marshal.ReadInt32(noDls).ToString())}";
            if (string.IsNullOrEmpty(log) || !System.IO.File.Exists(log)) { said += ", no collector log to read the roots from"; return roots; }
            long before = new System.IO.FileInfo(log).Length;
            GC_print_static_roots();
            string text;
            using (var stream = new System.IO.FileStream(log, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
            {
                stream.Seek(before, System.IO.SeekOrigin.Begin);
                text = new System.IO.StreamReader(stream).ReadToEnd();
            }
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, "From (0x[0-9a-fA-F]+) to (0x[0-9a-fA-F]+)"))
            {
                roots.Add((Convert.ToInt64(m.Groups[1].Value, 16), Convert.ToInt64(m.Groups[2].Value, 16)));
            }
            said += $", {roots.Count} ranges, {roots.Sum(r => r.Item2 - r.Item1) >> 10} KB";
            return roots;
        }

        // The library and nearest symbol at an address (a native global's name, for a static root)
        public static string Where(long address)
        {
            if (dladdr((IntPtr)address, out DlInfo info) == 0) return "?";
            string file = info.FileName == IntPtr.Zero ? "?" : System.IO.Path.GetFileName(Marshal.PtrToStringAnsi(info.FileName));
            string symbol = info.SymbolName == IntPtr.Zero ? "?" : Marshal.PtrToStringAnsi(info.SymbolName);
            return $"{file}:{symbol}+{address - (long)info.SymbolAddress}";
        }

        // How far below the stack's base an address is, for naming a slot the same way in every copy
        public static long BelowBase(long address) => (long)pthread_get_stackaddr_np(pthread_self()) - address;

        // The object at an address, by way of a handle the runtime makes for it, which the managed GCHandle then reads
        private static object FromAddress(IntPtr address)
        {
            IntPtr handle = mono_gchandle_new_v2(address, false);
            try { return GCHandle.FromIntPtr(handle).Target; }
            finally { mono_gchandle_free_v2(handle); }
        }

        // Whether FromAddress gives back the object itself: an object of its own, its address from a managed handle's
        // runtime side, and back
        private static bool ConvertsBack()
        {
            var probe = new object();
            var handle = GCHandle.Alloc(probe);
            try
            {
                IntPtr address = mono_gchandle_get_target_v2(GCHandle.ToIntPtr(handle));
                return address != IntPtr.Zero && ReferenceEquals(FromAddress(address), probe);
            }
            catch (Exception) { return false; }
            finally { handle.Free(); }
        }

        // ---- The runtime's own roots: what the collector marks from besides the threads' stacks and registers ----

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BlockFn(IntPtr block, UIntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PointerFn(IntPtr pointer, IntPtr data);
        [DllImport(Mono)] private static extern void GC_apply_to_all_blocks(BlockFn fn, UIntPtr data);
        [DllImport(Mono)] private static extern int GC_get_kind_and_size(IntPtr pointer, out UIntPtr size);
        [DllImport(Mono)] private static extern int GC_is_marked(IntPtr pointer);
        [DllImport(Mono)] private static extern UIntPtr GC_size(IntPtr pointer);
        [DllImport(Mono)] private static extern void GC_disable();
        [DllImport(Mono)] private static extern void GC_enable();
        [DllImport(Mono)] private static extern void mono_unity_gc_handles_foreach_get_target(PointerFn fn, IntPtr data);
        [DllImport(Mono)] private static extern void mono_unity_class_for_each(PointerFn fn, IntPtr data);
        [DllImport(Mono)] private static extern IntPtr mono_domain_get();
        [DllImport(Mono)] private static extern IntPtr mono_unity_class_try_get_vtable(IntPtr domain, IntPtr klass);
        [DllImport(Mono)] private static extern IntPtr mono_vtable_get_static_field_data(IntPtr vtable);
        [DllImport(Mono)] private static extern int mono_class_data_size(IntPtr klass);
        [DllImport(Mono)] private static extern IntPtr mono_class_get_type(IntPtr klass);
        [DllImport(Mono)] private static extern IntPtr mono_type_get_name(IntPtr type);
        [DllImport(Mono)] private static extern IntPtr mono_class_get_fields(IntPtr klass, ref IntPtr iterator);
        [DllImport(Mono)] private static extern IntPtr mono_field_get_name(IntPtr field);
        [DllImport(Mono)] private static extern uint mono_field_get_flags(IntPtr field);
        [DllImport(Mono)] private static extern uint mono_field_get_offset(IntPtr field);
        [DllImport(Mono)] private static extern IntPtr mono_field_get_type(IntPtr field);

        // The first game's own objects by address, sorted: whether a word points into one, with no reference made
        private static long[] _own;
        private static int _ownCount;
        // Where an object reference keeps its address in Mono's TypedReference (its type, then the address of the
        // variable), or -1 where that doesn't hold and a handle is made instead
        private static int _refOffset = -2;

        public static unsafe long AddressOf(object o)
        {
            if (_refOffset == -2)
            {
                var probe = new object();
                var handle = GCHandle.Alloc(probe);
                long real = (long)mono_gchandle_get_target_v2(GCHandle.ToIntPtr(handle));
                handle.Free();
                _refOffset = -1;
                foreach (int offset in new[] { 8, 0 })
                {
                    TypedReference r = __makeref(probe);
                    if (**(long**)((byte*)&r + offset) == real) { _refOffset = offset; break; }
                }
            }
            if (_refOffset >= 0)
            {
                TypedReference r = __makeref(o);
                return **(long**)((byte*)&r + _refOffset);
            }
            var h = GCHandle.Alloc(o);
            try { return (long)mono_gchandle_get_target_v2(GCHandle.ToIntPtr(h)); }
            finally { h.Free(); }
        }

        /** The first game's own objects taken by address (boxed copies of structs left out), or let go with null. */
        public static void SetOwn(HashSet<object> own)
        {
            if (own == null) { _own = null; _ownCount = 0; return; }
            var addresses = new long[own.Count];
            int n = 0;
            foreach (var o in own) if (o != null && !o.GetType().IsValueType) addresses[n++] = AddressOf(o);
            Array.Sort(addresses, 0, n);
            _own = addresses;
            _ownCount = n;
        }

        public static int OwnCount => _ownCount;

        // Whether a word points into one of the first game's own objects: the start of the heap block it lands in, if
        // any, among them
        public static bool PointsIntoOwn(long word)
        {
            if (_ownCount == 0 || word < _own[0] || word < 0x100000000L) return false;
            long start = (long)GC_base((IntPtr)word);
            return start != 0 && Array.BinarySearch(_own, 0, _ownCount, start) >= 0;
        }

        // Whether the collector's last collection marked the object live: a stale word can point at a dead one not yet swept,
        // whose fields point at memory since reused, and reading its fields faults
        public static bool Marked(object o) => o != null && !o.GetType().IsValueType && GC_is_marked((IntPtr)AddressOf(o)) != 0;

        public static bool IsOwn(object o) => o != null && !o.GetType().IsValueType && _ownCount > 0 && Array.BinarySearch(_own, 0, _ownCount, AddressOf(o)) >= 0;

        // What the callbacks write into: the runtime calls them under its own locks, so they only write numbers down
        private static unsafe long* _found;
        private static int _foundCount, _foundCap;
        private static readonly long[] KindBlocks = new long[64], KindBytes = new long[64];
        private static long _alsoSize;
        private static bool _allBlocks;
        private static readonly BlockFn OnBlock = (block, data) =>
        {
            int kind = GC_get_kind_and_size(block, out UIntPtr size);
            long s = (long)size;
            if (kind >= 0 && kind < 64) { KindBlocks[kind]++; KindBytes[kind] += Math.Max(s, 4096); }
            if ((_allBlocks || kind == 1 || kind == 2 || s == _alsoSize) && _foundCount < _foundCap)
            {
                unsafe
                {
                    _found[2 * _foundCount] = (long)block;
                    _found[2 * _foundCount + 1] = ((long)kind << 48) | s;
                }
                _foundCount++;
            }
        };
        private static readonly PointerFn OnPointer = (pointer, data) =>
        {
            if (_foundCount < _foundCap) { unsafe { _found[_foundCount] = (long)pointer; } _foundCount++; }
        };

        private static unsafe long[] Collect(Action call, int cap, int stride)
        {
            _found = (long*)Marshal.AllocHGlobal(cap * stride * 8);
            _foundCap = cap;
            _foundCount = 0;
            try
            {
                call();
                var result = new long[_foundCount * stride];
                for (int i = 0; i < result.Length; i++) result[i] = _found[i];
                return result;
            }
            finally { Marshal.FreeHGlobal((IntPtr)_found); _found = null; _foundCap = 0; }
        }

        /** One word of the runtime's own roots that points at an object, and what holds it. */
        public sealed class RootWord
        {
            public string Holder;
            // static, thread-static, handle, uncollectable or conservative
            public string Category;
            public long Slot;
            public long Word;
            // Whether it can be written over without breaking the runtime: a static field's, a thread-static's, or a
            // managed object's field; not a handle's or the runtime's own tables
            public bool Zeroable;
            // A static field's: its class and offset, named only when it's reported
            public IntPtr Class;
            public long Offset;

            public string Where => Class != IntPtr.Zero ? $"static {FieldAt(Class, Offset)} [0x{Word:x}]" : Holder;
        }

        /**
         * Every word of the runtime's own roots, but the threads' stacks and registers: every class's static fields
         * (closed generic types' too, which no reflection over assemblies' types finds), every thread's thread-static
         * data, the strong GC handles, the rest of the collector's uncollectable memory, and the objects it scans
         * conservatively (its NORMAL kind). Only words pointing at a managed object; each with what holds it. Done with
         * the collector off, so no block it lists goes meanwhile.
         */
        public static unsafe List<RootWord> RuntimeRootWords(out string summary, bool conservative = false)
        {
            var words = new List<RootWord>();
            var said = new List<string>();
            IntPtr domain = mono_domain_get();

            // Every class's static data, by where it starts
            long[] classes = Collect(() => mono_unity_class_for_each(OnPointer, IntPtr.Zero), 1 << 20, 1);
            var statics = new Dictionary<long, (IntPtr Class, long Size)>();
            foreach (long klass in classes)
            {
                IntPtr vtable = mono_unity_class_try_get_vtable(domain, (IntPtr)klass);
                if (vtable == IntPtr.Zero) continue;
                IntPtr data = mono_vtable_get_static_field_data(vtable);
                if (data == IntPtr.Zero) continue;
                int size = mono_class_data_size((IntPtr)klass);
                if (size > 0) statics[(long)data] = ((IntPtr)klass, size);
            }
            long staticWords = 0;
            foreach (var pair in statics)
            {
                // Only static data in the collector's heap is scanned (its uncollectable kind, every word as if a pointer):
                // the rest, outside it, isn't among its roots at all (static roots 0 KB)
                bool scanned = GC_is_heap_ptr((IntPtr)pair.Key) != 0;
                for (long at = pair.Key; at + 8 <= pair.Key + pair.Value.Size; at += 8)
                {
                    long word = *(long*)at;
                    if (!IsObject(word)) continue;
                    staticWords++;
                    words.Add(new RootWord { Holder = "static", Category = scanned ? "static" : "static, not scanned", Class = pair.Value.Class, Offset = at - pair.Key, Slot = at, Word = word, Zeroable = true });
                }
            }
            // Where the static data lives: which of the collector's kinds (how it scans it), or outside its heap
            var staticKinds = new Dictionary<string, int>();
            foreach (long data in statics.Keys)
            {
                string where = GC_is_heap_ptr((IntPtr)data) == 0 ? "outside the heap" : $"kind {GC_get_kind_and_size((IntPtr)data, out _)}";
                staticKinds[where] = staticKinds.TryGetValue(where, out int n) ? n + 1 : 1;
            }
            said.Add($"{classes.Length} classes, {statics.Count} with static data ({string.Join(", ", staticKinds.Select(k => $"{k.Key} {k.Value}"))}), {staticWords} words in it pointing at objects");

            // The strong handles' targets (the runtime keeps them in its own memory)
            long[] targets = Collect(() => mono_unity_gc_handles_foreach_get_target(OnPointer, IntPtr.Zero), 1 << 22, 1);
            foreach (long target in targets) words.Add(new RootWord { Holder = "a strong GC handle", Category = "handle", Slot = 0, Word = target });
            said.Add($"{targets.Length} strong handles");

            // The thread's own record, to find every thread's: its type's table and size
            var field = typeof(System.Threading.Thread).GetField("internal_thread", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            object mine = field?.GetValue(System.Threading.Thread.CurrentThread);
            long mineAt = mine == null ? 0 : AddressOf(mine);
            long threadTable = mineAt == 0 ? 0 : *(long*)mineAt;
            _alsoSize = mineAt == 0 ? -1 : (long)GC_size((IntPtr)mineAt);

            // The collector's own bounds of where a pointer into its heap can be
            IntPtr lowAt = dlsym((IntPtr)(-2), "GC_least_plausible_heap_addr"), highAt = dlsym((IntPtr)(-2), "GC_greatest_plausible_heap_addr");
            long low = lowAt == IntPtr.Zero ? 0x100000000L : Marshal.ReadInt64(lowAt);
            long high = highAt == IntPtr.Zero ? long.MaxValue : Marshal.ReadInt64(highAt);
            IntPtr rootSize = dlsym((IntPtr)(-2), "GC_root_size");
            said.Add($"heap 0x{low:x} to 0x{high:x}, static roots {(rootSize == IntPtr.Zero ? "?" : (Marshal.ReadInt64(rootSize) >> 10).ToString())} KB");

            GC_disable();
            try
            {
                Array.Clear(KindBlocks, 0, KindBlocks.Length);
                Array.Clear(KindBytes, 0, KindBytes.Length);
                long[] blocks = Collect(() => GC_apply_to_all_blocks(OnBlock, UIntPtr.Zero), 1 << 24, 2);
                said.Add("blocks by kind: " + string.Join(", ", Enumerable.Range(0, 64).Where(k => KindBlocks[k] > 0).Select(k => $"{k} {KindBlocks[k]} ({KindBytes[k] >> 20} MB)")));
                var chunks = new List<long>();
                var threadRecords = new List<long>();
                long uncollectable = 0, normal = 0;
                for (int b = 0; b < blocks.Length; b += 2)
                {
                    long block = blocks[b];
                    int kind = (int)(blocks[b + 1] >> 48);
                    long size = blocks[b + 1] & 0xFFFFFFFFFFFFL;
                    if (size <= 0) continue;
                    long count = size > 2048 ? 1 : 4096 / size;
                    for (long i = 0; i < count; i++)
                    {
                        long start = block + i * size;
                        if (GC_is_marked((IntPtr)start) == 0) continue;
                        if ((kind != 1 || !conservative) && kind != 2)
                        {
                            if (threadTable != 0 && *(long*)start == threadTable) threadRecords.Add(start);
                            continue;
                        }
                        if (kind == 2 && statics.ContainsKey(start)) continue;
                        if (kind == 2 && *(long*)start == start) chunks.Add(start);
                        // One of the first game's own objects holds nothing of it from outside
                        if (kind == 1 && PointsIntoOwn(start)) continue;
                        if (kind == 2) uncollectable++; else normal++;
                        string holder = null;
                        bool managed = false;
                        for (long at = start; at + 8 <= start + size; at += 8)
                        {
                            long word = *(long*)at;
                            if (word < low || word > high || word == start || !IsObject(word)) continue;
                            if (holder == null)
                            {
                                string type = kind == 1 ? TypeAt((IntPtr)start) : null;
                                managed = type != null;
                                holder = kind == 2 ? $"uncollectable 0x{start:x} ({size} B)" : $"conservative 0x{start:x} ({size} B, {type ?? "not managed"})";
                            }
                            words.Add(new RootWord { Holder = holder, Category = kind == 2 ? "uncollectable" : "conservative", Slot = at, Word = word, Zeroable = managed });
                        }
                    }
                }
                said.Add($"{uncollectable} uncollectable objects, {normal} conservative ones, {chunks.Count} thread-static blocks, {threadRecords.Count} thread records");

                // Each thread's thread-static data: its first block points at itself, and holds the others' addresses
                var chunkOf = new Dictionary<long, string>();
                var threadOf = new Dictionary<long, string>();
                var live = LiveThreadNames();
                var staticData = typeof(object).Assembly.GetType("System.Threading.InternalThread")?.GetField("static_data", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var threadId = typeof(object).Assembly.GetType("System.Threading.InternalThread")?.GetField("thread_id", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                foreach (long record in threadRecords)
                {
                    object thread = FromAddress((IntPtr)record);
                    if (thread == null || staticData == null || threadId == null) continue;
                    long data = (long)(ulong)(UIntPtr)staticData.GetValue(thread);
                    long id = (long)threadId.GetValue(thread);
                    // Named only if it's running: a thread gone has no name to ask for
                    if (data != 0) threadOf[data] = live.TryGetValue(id, out string text) ? text : $"thread 0x{id:x} (not running)";
                }
                foreach (long chunk in chunks)
                {
                    string thread = threadOf.TryGetValue(chunk, out string t) ? t : "an unnamed thread";
                    chunkOf[chunk] = $"{thread}'s thread-statics, block 0";
                    for (int i = 1; i < 8; i++)
                    {
                        long other = *(long*)(chunk + 8 * i);
                        if (other != 0 && !chunkOf.ContainsKey(other)) chunkOf[other] = $"{thread}'s thread-statics, block {i}";
                    }
                }
                foreach (var w in words)
                {
                    if (!w.Holder.StartsWith("uncollectable ")) continue;
                    long start = (long)GC_base((IntPtr)w.Slot);
                    if (chunkOf.TryGetValue(start, out string where)) { w.Holder = $"{where} (+{w.Slot - start})"; w.Category = "thread-static"; w.Zeroable = true; }
                }
            }
            finally { GC_enable(); }
            summary = string.Join("; ", said);
            return words;
        }

        // Every running thread's name by its pthread, this one's too
        private static Dictionary<long, string> LiveThreadNames()
        {
            var names = new Dictionary<long, string>();
            if (_task == 0) _task = task_self_trap();
            if (task_threads(_task, out IntPtr list, out uint count) != 0) return names;
            for (int i = 0; i < count; i++)
            {
                IntPtr pthread = pthread_from_mach_thread_np((uint)Marshal.ReadInt32(list, i * 4));
                if (pthread == IntPtr.Zero) continue;
                var name = new byte[64];
                pthread_getname_np(pthread, name, (IntPtr)name.Length);
                string text = System.Text.Encoding.UTF8.GetString(name).TrimEnd('\0');
                names[(long)pthread] = string.IsNullOrEmpty(text) ? $"thread 0x{(long)pthread:x}" : text;
            }
            return names;
        }

        /**
         * The heap's live objects by type, the largest first: every block of the collector's, each object in it the last
         * collection marked, counted by its type table (its first word), with the collector off meanwhile. Only managed
         * objects (a table outside the heap whose class reads as one) are named; the rest are summed as one line.
         */
        public static unsafe string HeapByType(int top)
        {
            var bytes = new Dictionary<long, long>();
            var counts = new Dictionary<long, long>();
            var sample = new Dictionary<long, long>();
            long total = 0;
            GC_disable();
            try
            {
                _allBlocks = true;
                _alsoSize = -1;
                long[] blocks;
                try { blocks = Collect(() => GC_apply_to_all_blocks(OnBlock, UIntPtr.Zero), 1 << 24, 2); }
                finally { _allBlocks = false; }
                for (int b = 0; b < blocks.Length; b += 2)
                {
                    long block = blocks[b];
                    long size = blocks[b + 1] & 0xFFFFFFFFFFFFL;
                    if (size <= 0) continue;
                    long count = size > 2048 ? 1 : 4096 / size;
                    for (long i = 0; i < count; i++)
                    {
                        long start = block + i * size;
                        if (GC_is_marked((IntPtr)start) == 0) continue;
                        long table = *(long*)start;
                        total += size;
                        bytes[table] = (bytes.TryGetValue(table, out long n) ? n : 0) + size;
                        counts[table] = (counts.TryGetValue(table, out long c) ? c : 0) + 1;
                        if (!sample.ContainsKey(table)) sample[table] = start;
                    }
                }
            }
            finally { GC_enable(); }
            var lines = new List<string>();
            long named = 0, other = 0;
            foreach (var pair in bytes.OrderByDescending(x => x.Value))
            {
                string type = TypeAt((IntPtr)sample[pair.Key]);
                if (type == null) { other += pair.Value; continue; }
                named += pair.Value;
                if (lines.Count < top) lines.Add($"{type} {pair.Value >> 20} MB ({counts[pair.Key]})");
            }
            return $"{total >> 20} MB marked: {string.Join(", ", lines)}; not managed objects {other >> 20} MB";
        }

        // Whether a word points at the start of a managed object
        private static bool IsObject(long word)
        {
            if (word < 0x100000000L || (word & 7) != 0) return false;
            long start = (long)GC_base((IntPtr)word);
            return start != 0 && TypeAt((IntPtr)start) != null;
        }

        // The class's name and the static field at this offset of its static data
        private static string FieldAt(IntPtr klass, long offset)
        {
            string name = "?";
            IntPtr full = mono_type_get_name(mono_class_get_type(klass));
            if (full != IntPtr.Zero) name = Marshal.PtrToStringAnsi(full);
            IntPtr iterator = IntPtr.Zero, field;
            while ((field = mono_class_get_fields(klass, ref iterator)) != IntPtr.Zero)
            {
                uint flags = mono_field_get_flags(field);
                // Static, not a constant
                if ((flags & 0x10) == 0 || (flags & 0x40) != 0) continue;
                if (mono_field_get_offset(field) != offset) continue;
                IntPtr type = mono_type_get_name(mono_field_get_type(field));
                return $"{name}.{Marshal.PtrToStringAnsi(mono_field_get_name(field))} ({(type == IntPtr.Zero ? "?" : Marshal.PtrToStringAnsi(type))})";
            }
            return $"{name} (+{offset})";
        }

        [DllImport(Mono)] private static extern IntPtr mono_jit_info_table_find(IntPtr domain, IntPtr address);
        [DllImport(Mono)] private static extern IntPtr mono_jit_info_get_method(IntPtr info);
        [DllImport(Mono)] private static extern IntPtr mono_method_full_name(IntPtr method, bool signature);

        /**
         * A thread's return addresses, innermost first: its pc and lr, then each frame's saved lr up its chain of frame
         * pointers, read while it's held still (nothing but the kernel's reads meanwhile, as it may hold the runtime's
         * locks). ARM64.
         */
        public static List<long> Backtrace(uint thread, long top, int most)
        {
            // Everything allocated before the thread is held: an allocation while it's held, if it holds the collector's
            // lock, would wait for it forever
            var found = new List<long>(most + 2);
            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return found;
            var state = new uint[68];
            var frames = new long[most + 2];
            int count = 0;
            uint words = 68;
            if (thread_suspend(thread) != 0) return found;
            try
            {
                if (thread_get_state(thread, 6, state, ref words) == 0)
                {
                    long fp = (long)state[58] | ((long)state[59] << 32), lr = (long)state[60] | ((long)state[61] << 32);
                    long sp = (long)state[62] | ((long)state[63] << 32), pc = (long)state[64] | ((long)state[65] << 32);
                    frames[count++] = pc;
                    frames[count++] = lr;
                    while (count < most && fp >= sp && fp < top && (fp & 7) == 0)
                    {
                        if (!TryRead(fp + 8, out long ret) || !TryRead(fp, out long next)) break;
                        frames[count++] = ret;
                        if (next <= fp) break;
                        fp = next;
                    }
                }
            }
            finally { thread_resume(thread); }
            for (int i = 0; i < count; i++) found.Add(frames[i]);
            return found;
        }

        /**
         * A stack word in full: its value (and as two 32-bit halves, as two numbers side by side would read), where in
         * which object it points, the two words on each side of it, and the frames it lies between, each frame record
         * named by the function it belongs to (the thread held still for a moment to read its chain of them). ARM64.
         */
        public static string WordDetail(uint thread, long address, long top)
        {
            if (!TryRead(address, out long word)) return "";
            var near = new List<string>();
            for (int k = -2; k <= 2; k++)
                if (TryRead(address + 8 * k, out long w)) near.Add((k == 0 ? "*" : "") + $"0x{w:x}");
            const int Most = 96;
            var state = new uint[68];
            var fps = new long[Most];
            var pcs = new long[Most];
            int n = 0;
            uint words = 68;
            if (thread_suspend(thread) == 0)
            {
                try
                {
                    if (thread_get_state(thread, 6, state, ref words) == 0)
                    {
                        long fp = (long)state[58] | ((long)state[59] << 32), pc = (long)state[64] | ((long)state[65] << 32);
                        while (n < Most && fp > 0x1000 && fp < top && (fp & 7) == 0)
                        {
                            fps[n] = fp;
                            pcs[n] = pc;
                            n++;
                            if (!TryRead(fp + 8, out long ret) || !TryRead(fp, out long next) || next <= fp) break;
                            pc = ret;
                            fp = next;
                        }
                    }
                }
                finally { thread_resume(thread); }
            }
            string owner = "no frame found";
            if (n > 0 && address < fps[0]) owner = $"{fps[0] - address} below the innermost frame record, of {NameCode(pcs[0])}";
            for (int i = 0; i < n; i++)
            {
                long low = fps[i], high = i + 1 < n ? fps[i + 1] : top;
                if (address < low || address >= high) continue;
                owner = $"{address - low} above the frame record of {NameCode(pcs[i])} (frame {i} of {n}), {high - address} below {(i + 1 < n ? "that of " + NameCode(pcs[i + 1]) : "the stack's base")}";
                break;
            }
            return $" {{raw 0x{word:x}, as halves {(int)(word >> 32)} and {(int)(word & 0xffffffff)}, {TypeInto(word) ?? "no object"}; around: {string.Join(" ", near)}; {owner}}}";
        }

        // A code address by its managed method (the JIT's), or its library and symbol
        public static string NameCode(long address)
        {
            IntPtr info = mono_jit_info_table_find(mono_domain_get(), (IntPtr)address);
            if (info != IntPtr.Zero)
            {
                IntPtr method = mono_jit_info_get_method(info);
                IntPtr name = method == IntPtr.Zero ? IntPtr.Zero : mono_method_full_name(method, false);
                if (name != IntPtr.Zero) return Marshal.PtrToStringAnsi(name);
            }
            string where = Where(address);
            return where.Contains("+") ? where.Substring(0, where.LastIndexOf('+')) : where;
        }

        // For the slot watch: a word read through the kernel, and the type of the object a word points into, if any
        public static bool ReadWord(long address, out long value) => TryRead(address, out value);

        public static string TypeInto(long word)
        {
            if (word < 0x100000000L) return null;
            IntPtr start = GC_base((IntPtr)word);
            if (start == IntPtr.Zero) return null;
            // Where in the object it points (0: at its start, as a reference does), and the object's size
            string type = TypeAt(start) ?? "a block not an object";
            return $"{type} (+{word - (long)start} of {(long)GC_size(start)} B)";
        }

        /** The managed object at the start of a word's heap block, or null. */
        public static object ObjectAt(long word)
        {
            if (!ConvertsBack() || word < 0x100000000L) return null;
            IntPtr start = GC_base((IntPtr)word);
            if (start == IntPtr.Zero || TypeAt(start) == null) return null;
            return FromAddress(start);
        }

        private static uint _task;
        // The runtime's domain, as every managed object's type table names it (a MonoVTable: its class, its collector's
        // descriptor, then its domain), read from an object of this method's own
        private static long _domain;

        // A word at any address, or false where none can be read: through the kernel, so memory that isn't mapped is an
        // answer, not a crash
        private static unsafe bool TryRead(long address, out long value)
        {
            long word = 0;
            if (_task == 0) _task = task_self_trap();
            bool read = address >= 0x1000 && (address & 7) == 0 && vm_read_overwrite(_task, (ulong)address, 8, (ulong)(&word), out ulong n) == 0 && n == 8;
            value = word;
            return read;
        }

        // The type of the object at a heap block's start, or null if its first word isn't a managed type's table: one
        // outside the heap whose domain is the runtime's and whose class reads as one
        private static unsafe string TypeAt(IntPtr start)
        {
            if (_domain == 0)
            {
                var probe = new object();
                var handle = GCHandle.Alloc(probe);
                try
                {
                    long address = (long)mono_gchandle_get_target_v2(GCHandle.ToIntPtr(handle));
                    if (!TryRead(address, out long table) || !TryRead(table + 16, out _domain)) return null;
                }
                finally { handle.Free(); }
            }
            if (!TryRead((long)start, out long vtable) || vtable < 0x100000000L || GC_is_heap_ptr((IntPtr)vtable) != 0) return null;
            if (!TryRead(vtable + 16, out long domain) || domain != _domain) return null;
            if (!TryRead(vtable, out long klass) || klass < 0x100000000L || GC_is_heap_ptr((IntPtr)klass) != 0 || !TryRead(klass, out _)) return null;
            IntPtr name = mono_class_get_name((IntPtr)klass);
            if (name == IntPtr.Zero || !TryRead((long)name & ~7L, out _)) return null;
            string space = Marshal.PtrToStringAnsi(mono_class_get_namespace((IntPtr)klass));
            string own = Marshal.PtrToStringAnsi(name);
            return string.IsNullOrEmpty(space) ? own : $"{space}.{own}";
        }
    }
}
