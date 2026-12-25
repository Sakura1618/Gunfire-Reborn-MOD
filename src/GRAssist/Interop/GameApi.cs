using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Logging;

namespace GRAssist;

/// <summary>
/// Type-resolution + reflection layer over the Il2CppInterop assemblies.
///
/// Why reflection for the game API: Il2CppInterop does not emit IL2CPP *fields* as C# fields —
/// it emits them as properties (verified: the interop Assembly-CSharp.dll contains
/// `get_rotateSpeed`/`set_rotateSpeed`, `get_pcsetaimAssist`, `get_MainCameraCom`, ...). The
/// v0.3.0 probe used <c>Type.GetField</c> and therefore always read <c>null</c> (heartbeat
/// showed `rot= sens= wdis= hasTgt=` empty). Every accessor here tries property-then-field.
///
/// Nothing in here throws: a missing member logs once and yields null/false, so a game update
/// degrades to warnings instead of a crash.
/// </summary>
internal static class GameApi
{
    public static ManualLogSource Log;

    private static readonly Dictionary<string, Type> ByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, MemberInfo> MemberCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, MethodInfo> MethodCache = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);

    // v0.28.0: FlattenHierarchy is REQUIRED for inherited statics. `Singleton<T>.instance` (api-27663057:3690) is
    // declared on the generic base, so without this flag `DataHelper.ItemData.instance` - and every other
    // singleton - resolves to null ("ESP_NAME_API unavailable cls=DataHelper.ItemData member=instance").
    private const BindingFlags SAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                      BindingFlags.FlattenHierarchy;
    private const BindingFlags IAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    /// <summary>Index every type of every loaded assembly once (called from Plugin.Load).</summary>
    public static void Index()
    {
        int types = 0, asms = 0;
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] ts;
            try { ts = a.GetTypes(); } catch { continue; }
            asms++;
            foreach (var t in ts)
            {
                types++;
                var fn = t.FullName ?? t.Name;
                if (!ByName.ContainsKey(fn)) ByName[fn] = t;
                if (!ByName.TryGetValue(t.Name, out var first)) ByName[t.Name] = t;
                else if (first != t && !string.Equals(first.FullName, fn, StringComparison.Ordinal))
                    AmbiguousShort.Add(t.Name);
            }
        }
        Log?.LogInfo($"[api] indexed {types} types from {asms} assemblies ({AmbiguousShort.Count} ambiguous short names)");
    }

    // v0.33.0 (review: the first type with a short name silently won): short names that more than one type
    // carries. T() still returns the first match (behaviour unchanged) but says so once per name.
    private static readonly HashSet<string> AmbiguousShort = new(StringComparer.Ordinal);

    public static void Warn(string msg)
    {
        if (Warned.Add(msg)) Log?.LogWarning("[api] " + msg);
    }

    /// <summary>Resolve a type by full name, nested-name ('A+B' or 'A.B'), or simple name.</summary>
    public static Type T(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (ByName.TryGetValue(name, out var t)) { NoteAmbiguous(name, name, t); return t; }
        var alt = name.Replace('.', '+');
        if (ByName.TryGetValue(alt, out t)) return t;
        var alt2 = name.Replace('+', '.');
        if (ByName.TryGetValue(alt2, out t)) return t;
        var simple = name.Contains('.') ? name.Substring(name.LastIndexOf('.') + 1) : name;
        if (!ByName.TryGetValue(simple, out t)) return null;
        NoteAmbiguous(name, simple, t);
        return t;
    }

    private static readonly HashSet<string> WarnedAmbiguous = new(StringComparer.Ordinal);

    /// <summary>One warning per ambiguous short name actually used for a lookup (cheap on the hot path: a set probe).</summary>
    private static void NoteAmbiguous(string asked, string shortName, Type t)
    {
        // an exact full-name hit (global-namespace types: FullName == Name) is not ambiguous
        if (string.Equals(t.FullName, asked, StringComparison.Ordinal)) return;
        if (!AmbiguousShort.Contains(shortName) || !WarnedAmbiguous.Add(shortName)) return;
        Warn($"type '{asked}' resolved by AMBIGUOUS short name '{shortName}' -> {t.FullName}; prefer the full name");
    }

    /// <summary>
    /// v0.33.0 (perf): a compiled getter for a static property (Il2CppInterop exposes IL2CPP static fields as
    /// properties), i.e. one delegate call instead of <c>PropertyInfo.GetValue</c> per read. Null when the member
    /// is not a readable static property of exactly type <typeparamref name="TValue"/> - callers keep
    /// <see cref="GetStatic"/> as the fallback.
    /// </summary>
    public static Func<TValue> StaticGetter<TValue>(string type, string name)
    {
        try
        {
            var t = T(type);
            if (t == null) return null;
            var p = t.GetProperty(name, SAny);
            var g = p?.GetGetMethod(true);
            if (g == null || !g.IsStatic || g.ReturnType != typeof(TValue)) return null;
            return (Func<TValue>)Delegate.CreateDelegate(typeof(Func<TValue>), g);
        }
        catch { return null; }
    }

    private static MemberInfo FindMember(Type t, string name, bool isStatic)
    {
        var key = (isStatic ? "S|" : "I|") + t.FullName + "|" + name;
        if (MemberCache.TryGetValue(key, out var cached)) return cached;
        var bf = isStatic ? SAny : IAny;
        MemberInfo m = null;
        try { m = t.GetProperty(name, bf); } catch { }
        if (m == null) { try { m = t.GetField(name, bf); } catch { } }
        MemberCache[key] = m;
        return m;
    }

    public static object Get(Type t, string name, object inst = null)
    {
        if (t == null) return null;
        var m = FindMember(t, name, inst == null);
        try
        {
            if (m is PropertyInfo p) return p.GetValue(inst);
            if (m is FieldInfo f) return f.GetValue(inst);
        }
        catch (Exception e) { Warn($"{t.Name}.{name} get threw {e.GetType().Name}: {e.Message}"); }
        return null;
    }

    public static object GetStatic(string type, string name)
    {
        var t = T(type);
        if (t != null)
        {
            var m = FindMember(t, name, true);
            if (m != null) return Get(t, name);
        }
        // Fallback: read the IL2CPP static field directly (no generated accessor).
        if (NativeFields.TryGet(type, name, out var native)) return native;
        Warn($"{type}.{name} not found (managed or native static)");
        return null;
    }
    public static object GetInst(object inst, string name) => inst == null ? null : Get(inst.GetType(), name, inst);

    public static bool Set(Type t, string name, object value, object inst = null)
    {
        if (t == null) return false;
        var m = FindMember(t, name, inst == null);
        try
        {
            if (m is PropertyInfo p)
            {
                if (!p.CanWrite) { Warn($"{t.Name}.{name} has no setter"); return false; }
                p.SetValue(inst, value); return true;
            }
            if (m is FieldInfo f) { f.SetValue(inst, value); return true; }
        }
        catch (Exception e) { Warn($"{t.Name}.{name} set threw {e.GetType().Name}: {e.Message}"); }
        return false;
    }

    public static bool SetStatic(string type, string name, object value)
    {
        var t = T(type);
        if (t != null && FindMember(t, name, true) != null) return Set(t, name, value);
        if (NativeFields.TrySet(type, name, value)) return true;
        Warn($"{type}.{name} not writable (managed or native static)");
        return false;
    }
    public static bool SetInst(object inst, string name, object value) => inst != null && Set(inst.GetType(), name, value, inst);

    /// <summary>
    /// Resolve an overload by name, arity AND the runtime types of the arguments. The old name+arity match took
    /// whichever overload reflection enumerated first, so <c>Material.GetInt(string)</c> could resolve to
    /// <c>GetInt(int nameID)</c>; <c>Coerce</c> then ran <c>Convert.ToInt32("_OutLineRef")</c> and threw
    /// <c>FormatException: Input string was not in a correct format</c> — the v0.20.1
    /// `[api] Material.GetInt invoke threw FormatException` warning (the int read-back silently fell back to
    /// GetFloat). Score: exact type 3 &gt; assignable 2 &gt; numeric-convertible 1.
    /// </summary>
    private static MethodInfo FindMethod(Type t, string name, object[] args)
    {
        int argc = args.Length;
        var key = "M|" + t.FullName + "|" + name + "|" + argc + "|" + ArgKey(args);
        if (MethodCache.TryGetValue(key, out var cached)) return cached;
        MethodInfo found = null;
        int best = -1;
        try
        {
            foreach (var m in t.GetMethods(SAny | IAny))
            {
                if (m.Name != name) continue;
                var ps = m.GetParameters();
                if (ps.Length != argc) continue;
                int score = 0;
                for (int i = 0; i < argc; i++)
                {
                    var pt = ps[i].ParameterType;
                    var a = args[i];
                    if (a == null) { score += 1; continue; }
                    var at = a.GetType();
                    if (pt == at) score += 3;
                    else if (pt.IsAssignableFrom(at)) score += 2;
                    else if (IsNumeric(pt) && IsNumeric(at)) score += 1;
                }
                if (score > best) { best = score; found = m; }
            }
        }
        catch { }
        MethodCache[key] = found;
        if (found == null) Warn($"{t.Name}.{name}({argc} args) not found");
        return found;
    }

    private static bool IsNumeric(Type t) =>
        t == typeof(int) || t == typeof(float) || t == typeof(double) || t == typeof(long) ||
        t == typeof(short) || t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort) ||
        t == typeof(byte) || t == typeof(sbyte);

    private static string ArgKey(object[] args)
    {
        if (args.Length == 0) return "";
        var sb = new StringBuilder(args.Length * 8);
        for (int i = 0; i < args.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(args[i] == null ? "null" : args[i].GetType().Name);
        }
        return sb.ToString();
    }

    private static Exception Unwrap(Exception e) => e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;

    private static object Coerce(object v, Type p)
    {
        if (v == null) return null;
        if (p.IsInstanceOfType(v)) return v;
        if (p == typeof(float)) return Convert.ToSingle(v);
        if (p == typeof(int)) return Convert.ToInt32(v);
        if (p == typeof(bool)) return Convert.ToBoolean(v);
        if (p == typeof(double)) return Convert.ToDouble(v);
        if (p == typeof(string)) return v.ToString();
        return v;
    }

    public static object Call(Type t, string name, object inst, params object[] args)
    {
        if (t == null) return null;
        args ??= Array.Empty<object>();
        var mi = FindMethod(t, name, args);
        if (mi == null) return null;
        // v0.20.4: structural guard. A method that Harmony detoured has its native entry replaced by a
        // reverse-P/Invoke trampoline; invoking it from managed code is the class of call that can fail-fast
        // with "attempted to call a UnmanagedCallersOnly method from managed code". No call site in this plugin
        // targets a patched method (audit in triage-plugin-2026-10-18.md §3), so this must never fire; if it
        // ever does, fail closed and log the identity once instead of taking the process down.
        string owner = HookGuard.OwnerOf(mi);
        if (owner != null) { RefusePatched(mi, owner); return null; }
        try
        {
            var ps = mi.GetParameters();
            var coerced = new object[args.Length];
            for (int i = 0; i < args.Length; i++) coerced[i] = Coerce(args[i], ps[i].ParameterType);
            return mi.Invoke(inst, coerced);
        }
        catch (Exception e)
        {
            var u = Unwrap(e);
            Warn($"{t.Name}.{name} invoke threw {u.GetType().Name}: {u.Message}");
            return null;
        }
    }

    /// <summary>v0.20.4: invoke a game method through a cached <see cref="MethodInfo"/> (the TPS / field-write
    /// paths use these) with the same single-detour refusal as <see cref="Call"/>. Invocation exceptions are
    /// NOT caught here — the call sites already have their own error handling (TPS_ERR / try-catch).</summary>
    public static object InvokeGuarded(MethodInfo m, object inst, object[] args)
    {
        if (m == null) return null;
        string owner = HookGuard.OwnerOf(m);
        if (owner != null) { RefusePatched(m, owner); return null; }
        return m.Invoke(inst, args);
    }

    private static readonly HashSet<string> RefusedPatched = new(StringComparer.Ordinal);

    private static void RefusePatched(MethodInfo m, string owner)
    {
        try
        {
            string id = (m.DeclaringType?.FullName ?? "?") + "." + m.Name + "/" + m.GetParameters().Length;
            if (!RefusedPatched.Add(id)) return;
            Plugin.Heartbeat("CALL_PATCHED_REFUSED", id + " owner=" + owner +
                " (a detoured method was about to be invoked from managed code; call refused)");
        }
        catch { }
    }

    public static object CallStatic(string type, string name, params object[] args) => Call(T(type), name, null, args);
    public static object CallInst(object inst, string name, params object[] args) => inst == null ? null : Call(inst.GetType(), name, inst, args);

    // ---- convenience conversions -----------------------------------------------------------
    public static bool Bool(object o) { try { return o != null && Convert.ToBoolean(o); } catch { return false; } }
    public static float F(object o) { try { return o == null ? 0f : Convert.ToSingle(o); } catch { return 0f; } }
    public static int I(object o) { try { return o == null ? 0 : Convert.ToInt32(o); } catch { return 0; } }

    /// <summary>
    /// v0.20.2 — raw native pointer of an interop proxy, <c>IntPtr.Zero</c> when it cannot be read.
    /// <c>Il2CppObjectBase.Pointer</c> is NOT a plain field: its getter returns
    /// <c>il2cpp_gchandle_get_target(myGcHandle)</c> and THROWS once the proxy was collected — hence the guard.
    /// No game method is invoked.
    /// </summary>
    public static IntPtr Ptr(object o)
    {
        try
        {
            if (o is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase b) return b.Pointer;
            return IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// v0.20.2 — liveness of a cached interop proxy, checked before ANY invoke or cache reuse. Neither test
    /// invokes a game method:
    ///   1. <c>Il2CppObjectBase.WasCollected</c> / <c>Pointer</c> — the runtime keeps a weak GC handle per proxy,
    ///      so the target goes to zero once the native object was collected;
    ///   2. for a <c>UnityEngine.Object</c>-derived proxy, Unity's fake-null (<c>o != null</c> →
    ///      <c>IsNativeObjectAlive</c> → native <c>m_CachedPtr</c>), which a destroyed object fails.
    /// Any throw counts as "not alive". (Same contract as the v0.19.1 outline-revert guard.)
    /// </summary>
    public static bool Alive(object o)
    {
        try
        {
            if (o == null) return false;
            if (o is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase b)
            {
                if (b.WasCollected) return false;
                if (b.Pointer == IntPtr.Zero) return false;
            }
            if (o is UnityEngine.Object uo) return uo != null;
            return true;
        }
        catch { return false; }
    }
}
