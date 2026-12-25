using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace GRAssist;

/// <summary>
/// Local cl_formula globals, Steam 27663057. The logic interpreter is separate from Unity.
/// See docs/evidence/damage-caps-evidence.md. All RVAs here belong to m1logic4.dll.
/// </summary>
internal static partial class LocalLogic
{
    private const string FileHash = "2A575ADDA079AECEF15266F5D28AFE76BFF829370D0F8DF291A23101B94E8697";
    private const string PendingHash = "16494FE8E05B578735EE2FC42AC61A8017B8E0E8D5566F5EBAAA14BDBB5A76BF";
    private const int AddPendingRva = 0x4395B0, ThreadStateRva = 0xE484E8;
    private const int DictType = 0xD74890, ModuleType = 0xD68190, FunctionType = 0xD662A0;
    private const int StringType = 0xD6B840, IntegerType = 0xD72EF0;
    private const int AssignRva = 0x44BD60, DeallocRva = 0x442710;
    private const string Weapon = "g_MaxSingleDamage", Skill = "g_MaxPerformDamage";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetModuleFileName(IntPtr module, StringBuilder path, int size);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Pending(IntPtr arg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Enqueue(Pending call, IntPtr arg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Assign(IntPtr dict, IntPtr key, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Dealloc(IntPtr obj);

    // One outstanding request. The callback takes the latest desired state, including a cancellation
    // while the game was paused. Never wait for the interpreter to run a frame on Unity's thread.
    private static readonly object Sync = new();
    private static readonly Pending Callback = RunPending;
    private static IntPtr _module;
    private static Enqueue _enqueue;
    private static Assign _assign;
    private static Dealloc _dealloc;
    private static bool _pending, _unsupported;
    private static int _target, _applied;
    private static long _retryAt;
    private static volatile string _status = "off";
    internal static string DamageStatus => _status;

    // Only the interpreter thread may dereference these. The original INTS are retained, never edited.
    private static IntPtr _interpreter, _globals, _replacement, _weapon, _skill;

    private static bool Bind()
    {
        IntPtr module = GetModuleHandle("m1logic4.dll");
        if (module == IntPtr.Zero) return false;
        if (_enqueue != null && module == _module) return true;
        var path = new StringBuilder(1024);
        int len = GetModuleFileName(module, path, path.Capacity);
        if (len <= 0 || len >= path.Capacity) return false;
        using var file = File.OpenRead(path.ToString());
        using var sha = SHA256.Create();
        if (Convert.ToHexString(sha.ComputeHash(file)) != FileHash ||
            !CodeMatches(module + AddPendingRva, 207, PendingHash) ||
            !CodeMatches(module + AssignRva, 14, "BCC15E0C3174C8F905F0052008DFA98AC992D61ECC6D63D852885869A7CC4AF7") ||
            !CodeMatches(module + 0x44E350, 64, "4CC81A4DA96886F3E2CD04F6298BABB90D31D8CF29705949471F54D6641452BC"))
        {
            _unsupported = true;
            _status = "skipped reason=logic-build";
            return false;
        }
        _module = module;
        _assign = Marshal.GetDelegateForFunctionPointer<Assign>(module + AssignRva);
        _dealloc = Marshal.GetDelegateForFunctionPointer<Dealloc>(module + DeallocRva);
        _enqueue = Marshal.GetDelegateForFunctionPointer<Enqueue>(module + AddPendingRva);
        return true;
    }

    private static bool CodeMatches(IntPtr address, int size, string expected)
    {
        byte[] bytes = new byte[size];
        Marshal.Copy(address, bytes, 0, size);
        return Convert.ToHexString(SHA256.HashData(bytes)) == expected;
    }

    /// <summary>Unity thread. Zero restores. A new nonzero epoch restores first, then rechecks both defaults.</summary>
    internal static void RequestDamage(int epoch)
    {
        lock (Sync)
        {
            if (_target != epoch)
            {
                _target = epoch;
                _retryAt = 0;
                if (epoch == 0 && !_pending && !OwnsValues) _status = "off";
            }
            if (_pending || _unsupported) return;
            if (_applied == epoch && (epoch != 0 || !OwnsValues)) return;
            long now = Environment.TickCount64;
            if (now < _retryAt) return;
            _retryAt = now + 2000;
            if (!Bind())
            {
                if (!_unsupported) _status = "retry reason=no-logic";
                return;
            }
            _pending = true;
            try
            {
                if (_enqueue(Callback, IntPtr.Zero) == 0)
                {
                    _status = epoch == 0 ? "restoring" : "pending";
                    return;
                }
                _status = "retry reason=queue-full";
            }
            catch { _pending = false; throw; }
            _pending = false;
        }
    }

    private static bool OwnsValues => _weapon != IntPtr.Zero || _skill != IntPtr.Zero;

    private static int RunPending(IntPtr unused)
    {
        lock (Sync)
        {
            try
            {
                _status = Reconcile(_target);
            }
            catch (Exception e)
            {
                _status = "failed reason=" + e.GetType().Name;
            }
            finally { _pending = false; }
        }
        return 0; // Never propagate a managed exception or signal a Python exception to the game.
    }

    private static string Reconcile(int epoch)
    {
        if (!OwnsValues && epoch == 0) return "off";
        IntPtr thread = Ptr(_module, ThreadStateRva);
        if (thread == IntPtr.Zero || (uint)Marshal.ReadInt32(thread, 0x98) != GetCurrentThreadId())
            return "skipped reason=logic-thread";
        IntPtr interp = Ptr(thread, 16);
        if (interp == IntPtr.Zero) return "skipped reason=no-interpreter";
        if (_interpreter != interp)
        {
            // The old interpreter has gone away. Never dereference its objects in a new one.
            _weapon = _skill = _globals = _replacement = IntPtr.Zero;
            _interpreter = interp;
            _applied = 0;
        }
        IntPtr mod = Lookup(Ptr(interp, 16), "cl_formula", out _);
        if (!Is(mod, ModuleType)) return "skipped reason=no-formula";
        IntPtr dict = Ptr(mod, 16);
        IntPtr calc = Lookup(dict, "CalDamage", out _);
        if (!Is(calc, FunctionType) || Ptr(calc, 24) != dict ||
            Ptr(Ptr(_module + DictType, 112), 16) != _module + AssignRva ||
            Ptr(_module + IntegerType, 48) != _module + DeallocRva)
            return "skipped reason=layout";

        if (OwnsValues)
        {
            if (dict != _globals) return "skipped reason=globals-changed";
            if (!RestoreBoth()) return "retry reason=restore";
        }
        if (epoch == 0) return "restored";
        IntPtr weapon = Lookup(dict, Weapon, out var weaponKey);
        IntPtr skill = Lookup(dict, Skill, out var skillKey);
        IntPtr limit = Lookup(Ptr(interp, 32), "maxsize", out _);
        if (!NumberIs(weapon, 999_999_999) || !NumberIs(skill, 3_000_000_000))
            return "skipped reason=nonstandard-limits";
        if (!NumberIs(limit, long.MaxValue)) return "skipped reason=integer-range";

        _globals = dict;
        _replacement = limit;
        try
        {
            // Retain before the mapping slot decrefs either old value. No Python bytecode runs
            // between these two ordinary assignments of existing string keys and exact integers.
            Retain(weapon);
            _weapon = weapon;
            Retain(skill);
            _skill = skill;
            if (_assign(dict, weaponKey, limit) != 0 || _assign(dict, skillKey, limit) != 0 ||
                Lookup(dict, Weapon, out _) != limit || Lookup(dict, Skill, out _) != limit)
                return "failed reason=assign";
            _applied = epoch;
            return "applied originalWeapon=999999999 originalSkill=3000000000 units=0.01";
        }
        finally
        {
            if (_applied == 0 && OwnsValues) RestoreBoth();
        }
    }

    private static bool RestoreBoth()
    {
        _applied = 0;
        // Attempt both even if one was changed by another mod. Leave foreign values alone.
        return RestoreOne(Weapon, ref _weapon) & RestoreOne(Skill, ref _skill);
    }

    private static bool RestoreOne(string name, ref IntPtr held)
    {
        if (held == IntPtr.Zero) return true;
        IntPtr value = Lookup(_globals, name, out var key);
        if (value == _replacement &&
            (_assign(_globals, key, held) != 0 || Lookup(_globals, name, out _) != held)) return false;
        IntPtr original = held;
        held = IntPtr.Zero;
        long remaining = Marshal.ReadInt64(original) - 1;
        Marshal.WriteInt64(original, remaining);
        if (remaining == 0) _dealloc(original); // last reference after an external edit
        return true;
    }

    private static void Retain(IntPtr obj) => Marshal.WriteInt64(obj, checked(Marshal.ReadInt64(obj) + 1));
    private static IntPtr Ptr(IntPtr obj, int offset) => obj == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(obj, offset);
    private static bool Is(IntPtr obj, int type) => Ptr(obj, 8) == _module + type;

    private static bool NumberIs(IntPtr obj, long expected)
    {
        if (!Is(obj, IntegerType) || Marshal.ReadInt64(obj) <= 0) return false;
        long digits = Marshal.ReadInt64(obj, 16);
        if (digits < 1 || digits > 3) return false;
        for (int i = 0; i < digits; i++, expected >>= 30)
            if (Marshal.ReadInt32(obj, 24 + 4 * i) != (expected & 0x3fffffff)) return false;
        return expected == 0;
    }

    // Exact, combined CPython 3.6 dictionaries only. Borrowed keys never survive the callback.
    private static IntPtr Lookup(IntPtr dict, string name, out IntPtr key)
    {
        key = IntPtr.Zero;
        if (!Is(dict, DictType) || Ptr(dict, 40) != IntPtr.Zero) return IntPtr.Zero;
        IntPtr keys = Ptr(dict, 32);
        if (keys == IntPtr.Zero) return IntPtr.Zero;
        long size = Marshal.ReadInt64(keys, 8), count = Marshal.ReadInt64(keys, 32);
        if (size < 8 || size > 32768 || (size & (size - 1)) != 0 || count < 1 || count > size * 2 / 3)
            return IntPtr.Zero;
        IntPtr entry = keys + 40 + (int)size * (size <= 128 ? 1 : 2);
        for (int i = 0; i < count; i++, entry += 24)
        {
            IntPtr k = Ptr(entry, 8);
            if (!Is(k, StringType) || Marshal.ReadInt64(k, 16) != name.Length ||
                (Marshal.ReadByte(k, 32) & 0xfc) != 0xe4) continue;
            int j = 0;
            while (j < name.Length && Marshal.ReadByte(k, 48 + j) == name[j]) j++;
            if (j != name.Length) continue;
            key = k;
            return Ptr(entry, 16);
        }
        return IntPtr.Zero;
    }
}
