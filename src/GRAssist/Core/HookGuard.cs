using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Runtime;

namespace GRAssist;

/// <summary>
/// v0.18.1 — the folded-stub / exact-signature guard that EVERY Harmony patch of a game (IL2CPP) method in this
/// plugin must pass before it is installed.
///
/// WHY (crash of 2026-10-12, `dgw2_crash.log`): the IL2CPP Harmony backend detours the game method's NATIVE
/// address (Il2CppInterop.HarmonySupport 1.5.3, `Il2CppDetourMethodPatcher.DetourTo`) and marshals the raw
/// native arguments back into managed objects with `Il2CppObjectPool.Get&lt;T&gt;(IntPtr)` inside the generated
/// `(il2cpp -&gt; managed)` trampoline. That marshalling is built from the PATCHED METHOD's own parameter types
/// (`GenerateNativeToManagedTrampoline`: `array = Original.GetParameters()` then `EmitConvertArgumentToManaged`),
/// so a hook's own parameter declarations CANNOT influence it - what decides the layout is the ADDRESS:
///  * the linker folds identical method bodies (ICF), and `CServerArg.GetAimTargetPosition` is a `return default`
///    stub whose RVA `0x10A30F0` is shared by 109 methods. Patching it detours all 109; the first folded sibling
///    the game calls arrives with a completely different argument layout, the trampoline reads a non-pointer
///    stack/register slot as an IL2CPP object pointer, and `il2cpp_object_get_class` raises the hard
///    `AccessViolationException` (not a managed exception - it kills the process);
///  * a NULL object argument is safe: both the trampoline's `EmitCreateIl2CppObject` (`Brtrue` -&gt; `Ldnull`) and
///    `Il2CppObjectPool.Get&lt;T&gt;` (`ptr == IntPtr.Zero` -&gt; `default`) null-check it. Only a garbage pointer kills.
///
/// Deny-list (v0.33.0): EVERY address shared by 2+ methods in the current build, generated from
/// `build/dump-&lt;buildid&gt;/script.json` by `tools/gen_folded_stubs.mjs` into `FoldedStubs.g.cs` and applied only while
/// the running GameAssembly.dll matches its PE fingerprint. The three addresses that motivated the guard are in it:
///   0x10A30F0 — 109 methods: CServerArg.GetAimTargetPosition / GetSceneCenterPosition / CalCameraDir / … (§2.3 of
///               the decompiled-logic evidence)
///   0x10B8FD0 — 53 methods, including CServerArg.GetSpreadAccuracy.
///   0x715360  — 1583 methods: CCartoonBase.GetBullet / GetTraceBullet / …
///
/// The guard also refuses two bindings that resolve to the SAME address (proof of folding at runtime) and
/// records the resolved RVA of every binding in the `*_PATCH` line, so the evidence stays auditable.
/// </summary>
internal static class HookGuard
{
    // The folded-address table applies only to the exact GameAssembly.dll fingerprint checked during Load.
    public static bool VerifiedBuild { get; private set; }

    /// <summary>
    /// v0.33.0: compare the RUNNING GameAssembly.dll (PE TimeDateStamp + SizeOfImage, read from the mapped image)
    /// with the build <see cref="FoldedStubs"/> was generated for. Returns the HOOK_BUILD log line.
    /// </summary>
    public static string BuildCheck()
    {
        VerifiedBuild = false;
        try
        {
            long b = ModuleBase();
            if (b <= 0) return "MISMATCH reason=GameAssembly.dll base unreadable -> GRAssist inactive";
            var p = new IntPtr(b);
            int lfanew = Marshal.ReadInt32(p, 0x3C);
            uint stamp = unchecked((uint)Marshal.ReadInt32(p, lfanew + 8));
            uint size = unchecked((uint)Marshal.ReadInt32(p, lfanew + 24 + 56));
            VerifiedBuild = stamp == FoldedStubs.PeTimeDateStamp && size == FoldedStubs.PeSizeOfImage;
            string ids = $"stamp=0x{stamp:X8} size=0x{size:X} expected=0x{FoldedStubs.PeTimeDateStamp:X8}/0x{FoldedStubs.PeSizeOfImage:X} " +
                         $"build={FoldedStubs.GameBuildId} folded={FoldedStubs.Rva.Length}";
            return VerifiedBuild
                ? "ok " + ids + " (deny-list active)"
                : "MISMATCH " + ids + " -> GRAssist inactive (see docs/dev/game-update.md)";
        }
        catch (Exception e) { return "MISMATCH reason=" + e.GetType().Name + " -> GRAssist inactive"; }
    }

    /// <summary>Number of methods sharing <paramref name="rva"/> per the verified table (0 = not shared).</summary>
    private static int FoldedCount(long rva)
    {
        int i = Array.BinarySearch(FoldedStubs.Rva, rva);
        return i >= 0 ? FoldedStubs.Count[i] : 0;
    }

    /// <summary>RVA -> the first method we bound there. A second, different method at the same RVA proves the
    /// address is folded, so it is refused instead of detoured.</summary>
    private static readonly Dictionary<long, string> Claimed = new();

    /// <summary>Method identity -> the module that owns the ONE detour on it. Two Harmony instances detouring the
    /// same IL2CPP method create two reverse-P/Invoke trampolines for one native entry; a re-detour while the old
    /// thunk is still reachable is the state that produced the
    /// <c>attempted to call a UnmanagedCallersOnly method from managed code</c> fail-fast (v0.20.2 triage).
    /// The first owner wins; every later module is refused and logs why.</summary>
    private static readonly Dictionary<string, string> DetourOwner = new(StringComparer.Ordinal);
    private static int _claims, _refused;

    /// <summary>Claim the single detour slot of a game method. False = another module already patched it.</summary>
    public static bool Claim(MethodInfo m, string owner)
    {
        if (m == null) return false;
        try
        {
            string id = Identity(m);
            lock (DetourOwner)
            {
                if (DetourOwner.TryGetValue(id, out var other))
                {
                    if (other == owner) return true;
                    _refused++;
                    Plugin.Heartbeat("PATCH_OWNERS", "duplicate identity=" + id + " owner=" + other + " refused=" + owner);
                    return false;
                }
                DetourOwner[id] = owner;
                _claims++;
                return true;
            }
        }
        catch { return false; }
    }

    /// <summary>v0.20.2: the one-line startup assertion — <c>total</c> must equal <c>unique</c>.</summary>
    public static string Summary()
    {
        lock (DetourOwner)
            return "total=" + _claims + " unique=" + DetourOwner.Count + " duplicates=" + _refused;
    }

    /// <summary>The module that owns this method's detour, or null.</summary>
    public static string OwnerOf(MethodInfo m)
    {
        try { return DetourOwner.TryGetValue(Identity(m), out var o) ? o : null; }
        catch { return null; }
    }

    /// <summary>
    /// v0.20.2 — per-thread re-entrancy guard for Harmony hook bodies. A probe hook reads game properties
    /// (<c>CSkillBase.SkillID</c>, <c>m_checkbulletattdir</c>, …) from INSIDE a reverse-P/Invoke thunk; if any
    /// of those getters synchronously reaches the patched method again (network resync -> skill -> aim), the
    /// hook would recurse. Enter returns false on the nested entry, so the nested hook returns immediately.
    /// </summary>
    [ThreadStatic] private static bool _inHook;

    public static bool EnterHook()
    {
        if (_inHook) return false;
        _inHook = true;
        return true;
    }

    public static void ExitHook() { _inHook = false; }

    // v0.36.1 — "we are inside a direct game call" (一键回收 sends s2cnetwar.C2GSRecycleDrop from managed code, and the
    // game may run its own logic - and with it our detours - before that call returns; the F8 crash of 2026-10-26 07:33
    // died inside or right after such a call with no stack). While the depth is > 0 the hooks that check it
    // (InGameCall) do NOTHING and let the original run, and each entry is tallied so the RECYCLE_SEND post line names
    // the detours the game entered during the call. Main thread only (the sends and these hooks run there).
    private static int _gameCallDepth;
    private static readonly Dictionary<string, int> _hooksInCall = new(StringComparer.Ordinal);

    /// <summary>v0.36.1: a direct game call of ours is in progress - pass-through hooks must not run their bodies.</summary>
    public static bool InGameCall => _gameCallDepth > 0;

    public static void BeginGameCall()
    {
        if (_gameCallDepth++ == 0) _hooksInCall.Clear();
    }

    /// <summary>Ends the call and returns the tally of detours entered during it ("-" when none).</summary>
    public static string EndGameCall()
    {
        if (_gameCallDepth > 0) _gameCallDepth--;
        if (_gameCallDepth > 0 || _hooksInCall.Count == 0) return "-";
        var sb = new StringBuilder();
        foreach (var kv in _hooksInCall)
        {
            if (sb.Length > 0) sb.Append(',');
            sb.Append(kv.Key).Append(':').Append(kv.Value);
        }
        return sb.ToString();
    }

    /// <summary>Tally one pass-through entry of <paramref name="hook"/> (call only while <see cref="InGameCall"/>).</summary>
    public static void NoteHookInCall(string hook)
    {
        try
        {
            _hooksInCall.TryGetValue(hook, out int n);
            _hooksInCall[hook] = n + 1;
        }
        catch { }
    }

    private static long _moduleBase = -1;
    private static bool _unknownLogged;

    private const BindingFlags DeclaredAny = BindingFlags.Public | BindingFlags.NonPublic |
                                             BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    /// <summary>
    /// Resolve a game method by name + the EXACT parameter type list - never by parameter count alone (a count
    /// match can bind a different overload, which is the second way to get the crash above). `paramTypes` uses
    /// the interop type names, e.g. <c>"CSkillBase,CCartoonBase,Boolean"</c>; the empty string means 0 params.
    /// Returns null when nothing matches or when the name is ambiguous (the caller logs it as a failed bind).
    /// </summary>
    public static MethodInfo Resolve(Type t, string methodName, string paramTypes)
    {
        if (t == null) return null;
        MethodInfo found = null;
        foreach (var m in t.GetMethods(DeclaredAny))
        {
            if (m.Name != methodName) continue;
            if (Signature(m) != paramTypes) continue;
            if (found != null) return null;      // ambiguous: refuse instead of guessing
            found = m;
        }
        return found;
    }

    /// <summary>The interop parameter type names in order: "CSkillBase,CCartoonBase,Boolean".</summary>
    public static string Signature(MethodInfo m)
    {
        var ps = m.GetParameters();
        if (ps.Length == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < ps.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(ps[i].ParameterType.Name);
        }
        return sb.ToString();
    }

    /// <summary>
    /// null when the method is safe to patch; otherwise a short reason. The skip line is logged here
    /// (<c>&lt;tag&gt; skip reason=shared-stub rva=0x… name=…</c>).
    /// </summary>
    public static string Reject(MethodInfo m, string label, string tag)
    {
        if (!VerifiedBuild) return "unverified-build";
        try
        {
            if (!TryRva(m, out long rva))
            {
                if (!_unknownLogged)
                {
                    _unknownLogged = true;
                    Plugin.Heartbeat(tag, "skip reason=rva-unreadable name=" + label);
                }
                return "rva-unreadable";
            }
            int folded = FoldedCount(rva);
            if (folded > 1)
            {
                Plugin.Heartbeat(tag, "skip reason=shared-stub rva=" + Hex(rva) + " name=" + label +
                    " (ICF-folded address shared by " + folded + " methods; FoldedStubs.g.cs build " + FoldedStubs.GameBuildId + ")");
                return "shared-stub";
            }
            string id = Identity(m);
            if (Claimed.TryGetValue(rva, out var other) && other != id)
            {
                Plugin.Heartbeat(tag, "skip reason=shared-address rva=" + Hex(rva) + " name=" + label + " already=" + other);
                return "shared-address";
            }
            Claimed[rva] = id;
            return null;
        }
        catch (Exception e)
        {
            Plugin.Heartbeat(tag, "HookGuard_ERR " + e.GetType().Name + ": " + e.Message + " name=" + label);
            return "guard-error";
        }
    }

    /// <summary>The resolved RVA of a bound method as "0x…" (or "?"), for the <c>*_PATCH</c> evidence line.</summary>
    public static string RvaText(MethodInfo m) => TryRva(m, out long rva) ? Hex(rva) : "?";

    private static string Identity(MethodInfo m) =>
        (m.DeclaringType?.FullName ?? "?") + "." + m.Name + "(" + Signature(m) + ")";

    public static string Hex(long rva) => "0x" + rva.ToString("X");

    /// <summary>RVA of the method's native entry point, or false when it cannot be read.</summary>
    private static unsafe bool TryRva(MethodInfo m, out long rva)
    {
        rva = 0;
        try
        {
            // The interop assembly keeps one `NativeMethodInfoPtr_<signature>` static field per generated
            // method; its value is the IL2CPP MethodInfo*, and MethodInfo->methodPointer is the native entry.
            // Read the pointer through Il2CppInterop's own version handler instead of a hardcoded offset.
            var field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(m);
            if (field == null) return false;
            if (!(field.GetValue(null) is IntPtr miPtr) || miPtr == IntPtr.Zero) return false;
            var wrapped = UnityVersionHandler.Wrap((Il2CppMethodInfo*)(void*)miPtr);
            IntPtr methodPtr = wrapped.MethodPointer;
            long moduleBase = ModuleBase();
            if (methodPtr == IntPtr.Zero || moduleBase <= 0) return false;
            rva = methodPtr.ToInt64() - moduleBase;
            return rva > 0 && rva < FoldedStubs.PeSizeOfImage;
        }
        catch { return false; }
    }

    /// <summary>Base address of GameAssembly.dll (the dump's RVAs are relative to it).</summary>
    private static long ModuleBase()
    {
        if (_moduleBase >= 0) return _moduleBase;
        _moduleBase = 0;
        try
        {
            using var process = Process.GetCurrentProcess();
            foreach (ProcessModule mod in process.Modules)
            {
                if (!string.Equals(mod.ModuleName, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase)) continue;
                _moduleBase = mod.BaseAddress.ToInt64();
                break;
            }
        }
        catch { }
        return _moduleBase;
    }
}
