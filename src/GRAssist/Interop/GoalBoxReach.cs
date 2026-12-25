using System;
using System.Runtime.InteropServices;

namespace GRAssist;

// Shares the verified m1logic4 binding, interpreter queue and exact dictionary reader
// with the damage feature. There is no dependency on the RemoveDamageCaps setting.
internal static partial class LocalLogic
{
    // The original connection, scene, ownership, lock and level-goal checks stay in the game.
    // Only CLevelGoalBoxNpc receives a temporary radius, never CNPC or CBoxNPC.
    internal static class GoalBox
    {
        internal enum State { Waiting, Ready, Unavailable }
        private const string Radius = "m_InteractDis";
        private const int TypeType = 0xD7B750, TypeSet = 0x466930;
        private const string SetterHash = "7E1DA1893FA3F3172D99E519AE43EFD1DF541EAB9F6DAC2DB3659CE608C543E1";
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SetAttribute(IntPtr cls, IntPtr key, IntPtr value);
        private static readonly Pending Apply = Run;
        private static SetAttribute _set;
        private static IntPtr _boundModule, _owner, _value, _interp;
        private static int _targetId, _activeId, _rejectedId;
        private static bool _queued;
        private static long _expires, _retry;
        private static volatile string _result = "off";
        internal static string Result => _result;

        // Unity thread. The caller rechecks the actual solo room, target and unlock state.
        internal static State Prepare(int id)
        {
            lock (Sync)
            {
                long now = Environment.TickCount64;
                if (id <= 0 || _unsupported) return State.Unavailable;
                if (id != _targetId)
                {
                    _targetId = id;
                    _rejectedId = 0;
                    _retry = 0;
                    _expires = now + 1800;
                }
                if (_rejectedId == id || now >= _expires) return State.Unavailable;
                if (_activeId == id && !_queued) return State.Ready;
                Schedule(now);
                return State.Waiting;
            }
        }

        // Also called while idle so a full queue or a cancellation can never strand our change.
        internal static void Release()
        {
            lock (Sync)
            {
                if (_targetId != 0) { _targetId = _rejectedId = 0; _retry = 0; }
                if (_owner != IntPtr.Zero) Schedule(Environment.TickCount64);
            }
        }

        internal static void Expire()
        {
            lock (Sync)
            {
                if (_targetId == 0)
                {
                    if (_owner != IntPtr.Zero) Schedule(Environment.TickCount64);
                }
                else if (Environment.TickCount64 >= _expires) Release();
            }
        }

        private static void Schedule(long now)
        {
            if (_queued || now < _retry) return;
            _retry = now + 100;
            if (!Bind()) { _result = "unavailable"; _rejectedId = _targetId; return; }
            _queued = true;
            try
            {
                if (_enqueue(Apply, IntPtr.Zero) == 0) return;
                _result = "queue-full";
            }
            catch { _queued = false; throw; }
            _queued = false;
        }

        private static int Run(IntPtr unused)
        {
            lock (Sync)
            {
                try
                {
                    int id = Environment.TickCount64 < _expires ? _targetId : 0;
                    _result = ReconcileBox(id);
                    if (id != 0 && _activeId != id) _rejectedId = id;
                }
                catch (Exception ex) { _rejectedId = _targetId; _result = "failed-" + ex.GetType().Name; }
                finally { _queued = false; }
            }
            return 0;
        }

        private static IntPtr Class(IntPtr modules, string moduleName, string className)
        {
            var mod = Lookup(modules, moduleName, out _);
            if (!Is(mod, ModuleType)) return IntPtr.Zero;
            var cls = Lookup(Ptr(mod, 16), className, out _);
            return Is(cls, TypeType) ? cls : IntPtr.Zero;
        }

        // Local interpreter thread only. Do not use Unity APIs or retain any gameplay object.
        private static string ReconcileBox(int id)
        {
            if (id == 0 && _owner == IntPtr.Zero) return "off";
            IntPtr thread = Ptr(_module, ThreadStateRva);
            if (thread == IntPtr.Zero || (uint)Marshal.ReadInt32(thread, 0x98) != GetCurrentThreadId())
                return "wrong-thread";
            IntPtr interp = Ptr(thread, 16);
            if (interp == IntPtr.Zero) return "no-interpreter";
            if (interp != _interp || _module != _boundModule)
            {
                _owner = _value = IntPtr.Zero;
                _activeId = 0;
                _interp = interp;
                _set = null;
                _boundModule = _module;
            }
            if (Ptr(_module + TypeType, 152) != _module + TypeSet) return "setter-layout";
            if (_set == null)
            {
                if (!CodeMatches(_module + TypeSet, 48, SetterHash)) return "setter-build";
                _set = Marshal.GetDelegateForFunctionPointer<SetAttribute>(_module + TypeSet);
            }
            IntPtr modules = Ptr(interp, 16);
            IntPtr goal = Class(modules, "cl_npc.passboxnpc", "CLevelGoalBoxNpc");
            if (goal == IntPtr.Zero) return "no-class";
            IntPtr own = Ptr(goal, 264);
            if (!Is(own, DictType) || !Is(Lookup(own, "OnInteract", out _), FunctionType))
                return "class-layout";

            if (_owner != IntPtr.Zero)
            {
                if (goal != _owner) return "class-changed";
                // A value replaced by the game or another mod is not ours to remove.
                if (Lookup(own, Radius, out var key) == _value)
                {
                    if (id != 0 && _activeId == id) return "ready";
                    if (_set(goal, key, IntPtr.Zero) != 0 || Lookup(own, Radius, out _) != IntPtr.Zero)
                        return "restore-retry";
                }
                _activeId = 0;
                _owner = _value = IntPtr.Zero;
            }
            if (id == 0) return "restored";

            var box = Class(modules, "cl_npc.magicbox", "CBoxNPC");
            var npc = Class(modules, "cl_npc.mobject", "CNPC");
            if (box == IntPtr.Zero || npc == IntPtr.Zero || Ptr(goal, 256) != box || Ptr(box, 256) != npc)
                return "base-layout";
            IntPtr parent = Ptr(box, 264), root = Ptr(npc, 264);
            if (!Is(Lookup(parent, "BoxModelOpen", out _), FunctionType) ||
                !Is(Lookup(root, "ValidInteract", out _), FunctionType) ||
                !NumberIs(Lookup(root, Radius, out var attr), 5) ||
                Lookup(parent, Radius, out _) != IntPtr.Zero || Lookup(own, Radius, out _) != IntPtr.Zero)
                return "nonstandard";
            // Borrow an existing immutable Python integer; no edits to its value or to the
            // module it came from. The type setter holds/releases the reference itself.
            IntPtr constants = Lookup(modules, "cl_formula", out _);
            if (!Is(constants, ModuleType)) return "constants";
            IntPtr metres = Lookup(Ptr(constants, 16), "DAM_TYPE_NORMAL", out _);
            if (!NumberIs(metres, 2048)) return "integer";
            if (_set(goal, attr, metres) != 0) return "assign";
            _owner = goal;
            _value = metres;
            if (Lookup(own, Radius, out _) != metres) return "readback";
            _activeId = id;
            return "ready";
        }
    }
}
