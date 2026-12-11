using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace GRAssist;

/// <summary>
/// Raw IL2CPP static-field access, used as a fallback when the Il2CppInterop property for a
/// field is missing.
///
/// Context: Il2CppInterop normally emits IL2CPP fields as C# properties (verified in the
/// installed interop Assembly-CSharp.dll: <c>get_rotateSpeed</c>/<c>set_rotateSpeed</c>,
/// <c>get_pcsetaimAssist</c>/<c>set_pcsetaimAssist</c>, <c>get_aimAssist</c>,
/// <c>get_AutoAimatFlag</c>, <c>get_AimatMask</c>). The old v0.3.0 probe used
/// <c>Type.GetField</c>, which is why it always read blank. This class covers the residue:
/// fields with no generated accessor. It talks to the intact <c>il2cpp_*</c> C API in
/// GameAssembly.dll (201 exports, docs/dev/env.md §c) and reads the field's declared type so the
/// value is interpreted correctly (a bool is not read as a float).
/// </summary>
internal static class NativeFields
{
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_domain_get();
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_domain_get_assemblies(IntPtr domain, out IntPtr size);
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_assembly_get_image(IntPtr assembly);
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_image_get_name(IntPtr image);
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_class_from_name(IntPtr image, string ns, string name);
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_class_get_field_from_name(IntPtr klass, string name);
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_field_get_type(IntPtr field);
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_type_get_name(IntPtr type);
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern void il2cpp_field_static_get_value(IntPtr field, IntPtr outValue);
    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern void il2cpp_field_static_set_value(IntPtr field, IntPtr inValue);

    private static IntPtr _gameImage;
    private static bool _imageResolved;
    private static readonly Dictionary<string, IntPtr> ClassCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, IntPtr> FieldCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> TypeNameCache = new(StringComparer.Ordinal);

    private static IntPtr GameImage()
    {
        if (_imageResolved) return _gameImage;
        _imageResolved = true;
        try
        {
            var domain = il2cpp_domain_get();
            var arr = il2cpp_domain_get_assemblies(domain, out var size);
            int n = (int)size;
            for (int i = 0; i < n; i++)
            {
                var asm = Marshal.ReadIntPtr(arr, i * IntPtr.Size);
                var img = il2cpp_assembly_get_image(asm);
                if (img == IntPtr.Zero) continue;
                var namePtr = il2cpp_image_get_name(img);
                var name = namePtr == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(namePtr);
                if (name == "Assembly-CSharp.dll") { _gameImage = img; break; }
            }
        }
        catch (Exception e) { GameApi.Warn("NativeFields: image lookup failed: " + e.Message); }
        return _gameImage;
    }

    private static IntPtr Class(string fullName)
    {
        if (ClassCache.TryGetValue(fullName, out var c)) return c;
        c = IntPtr.Zero;
        try
        {
            var img = GameImage();
            if (img != IntPtr.Zero)
            {
                string ns = "", name = fullName;
                var dot = fullName.LastIndexOf('.');
                if (dot > 0 && !fullName.Contains("+")) { ns = fullName.Substring(0, dot); name = fullName.Substring(dot + 1); }
                c = il2cpp_class_from_name(img, ns, name);
                if (c == IntPtr.Zero && ns.Length > 0) c = il2cpp_class_from_name(img, "", fullName);
            }
        }
        catch (Exception e) { GameApi.Warn("NativeFields: class lookup " + fullName + " failed: " + e.Message); }
        ClassCache[fullName] = c;
        return c;
    }

    private static IntPtr Field(string fullName, string field)
    {
        var key = fullName + "|" + field;
        if (FieldCache.TryGetValue(key, out var f)) return f;
        f = IntPtr.Zero;
        try
        {
            var k = Class(fullName);
            if (k != IntPtr.Zero) f = il2cpp_class_get_field_from_name(k, field);
        }
        catch (Exception e) { GameApi.Warn("NativeFields: field lookup " + key + " failed: " + e.Message); }
        FieldCache[key] = f;
        return f;
    }

    private static string FieldTypeName(string fullName, string field)
    {
        var key = fullName + "|" + field;
        if (TypeNameCache.TryGetValue(key, out var n)) return n;
        n = null;
        try
        {
            var f = Field(fullName, field);
            if (f != IntPtr.Zero)
            {
                var t = il2cpp_field_get_type(f);
                if (t != IntPtr.Zero)
                {
                    var p = il2cpp_type_get_name(t);
                    if (p != IntPtr.Zero) n = Marshal.PtrToStringAnsi(p);
                }
            }
        }
        catch (Exception e) { GameApi.Warn("NativeFields: type of " + key + " failed: " + e.Message); }
        TypeNameCache[key] = n;
        return n;
    }

    /// <summary>Read a static field, interpreting it by its declared IL2CPP type.</summary>
    public static bool TryGet(string type, string field, out object value)
    {
        value = null;
        var f = Field(type, field);
        if (f == IntPtr.Zero) return false;
        var tn = FieldTypeName(type, field);
        var buf = Marshal.AllocHGlobal(16);
        try
        {
            il2cpp_field_static_get_value(f, buf);
            switch (tn)
            {
                case "System.Boolean": value = Marshal.ReadByte(buf) != 0; return true;
                case "System.Single": value = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(buf)), 0); return true;
                case "System.Int32": value = Marshal.ReadInt32(buf); return true;
                case "System.UInt32": value = (int)Marshal.ReadInt32(buf); return true;
                case "System.Int64": value = Marshal.ReadInt64(buf); return true;
                default: return false; // object/struct statics: not our use case
            }
        }
        catch (Exception e) { GameApi.Warn("NativeFields: read " + type + "." + field + " failed: " + e.Message); return false; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public static bool TrySet(string type, string field, object value)
    {
        var f = Field(type, field);
        if (f == IntPtr.Zero) return false;
        var tn = FieldTypeName(type, field);
        var buf = Marshal.AllocHGlobal(16);
        try
        {
            switch (tn)
            {
                case "System.Boolean": Marshal.WriteByte(buf, (byte)(Convert.ToBoolean(value) ? 1 : 0)); break;
                case "System.Single": Marshal.WriteInt32(buf, BitConverter.ToInt32(BitConverter.GetBytes(Convert.ToSingle(value)), 0)); break;
                case "System.Int32": Marshal.WriteInt32(buf, Convert.ToInt32(value)); break;
                case "System.Int64": Marshal.WriteInt64(buf, Convert.ToInt64(value)); break;
                default: return false;
            }
            il2cpp_field_static_set_value(f, buf);
            return true;
        }
        catch (Exception e) { GameApi.Warn("NativeFields: write " + type + "." + field + " failed: " + e.Message); return false; }
        finally { Marshal.FreeHGlobal(buf); }
    }
}
