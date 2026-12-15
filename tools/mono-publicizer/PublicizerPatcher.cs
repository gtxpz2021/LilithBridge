using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;

namespace LilithBridge.MonoPublicizer;

/// <summary>
/// BepInEx 5 preloader patcher. The old IL2CPP interop assembly exposed private
/// game members as public properties; the Mono game assemblies keep them
/// private. This patcher publicizes only the types/members that the
/// LilithBridge plugin actually references, so compiled member tokens resolve
/// on the Mono runtime without changing the rest of the game's surface area.
/// </summary>
public static class PublicizerPatcher
{
    private static readonly string[] TargetAssemblies =
    {
        "Assembly-CSharp", "Assembly-CSharp-firstpass",
        "UnityEngine", "UnityEngine.CoreModule", "UnityEngine.UI", "Unity.TextMeshPro",
        "UnityEngine.UIModule", "UnityEngine.TextRenderingModule", "UnityEngine.IMGUIModule",
        "UnityEngine.InputLegacyModule", "UnityEngine.ImageConversionModule",
        "UnityEngine.AudioModule", "UnityEngine.Physics2DModule",
        "spine-csharp", "spine-unity", "BehaviorDesigner.Runtime"
    };

    private sealed class Need
    {
        public readonly HashSet<string> Types = new(StringComparer.Ordinal);
        public readonly Dictionary<string, HashSet<string>> Fields = new(StringComparer.Ordinal);
        public readonly Dictionary<string, HashSet<string>> Methods = new(StringComparer.Ordinal);
        public int FieldCount => Fields.Values.Sum(x => x.Count);
        public int MethodCount => Methods.Values.Sum(x => x.Count);
    }

    private static readonly Dictionary<string, Need> Needs = new(StringComparer.Ordinal);
    private static readonly ManualLogSource Log = Logger.CreateLogSource("LilithBridge.MonoPublicizer");
    private static bool _scanned;

    private static bool Target(string name) => TargetAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static string ScopeName(TypeReference type)
    {
        var t = type;
        while (t is GenericInstanceType gi) t = gi.ElementType;
        while (t is TypeSpecification ts) t = ts.ElementType;
        return t.Scope?.Name ?? "";
    }

    private static string TypeKey(TypeReference type)
    {
        var t = type;
        while (t is GenericInstanceType gi) t = gi.ElementType;
        while (t is TypeSpecification ts) t = ts.ElementType;
        return t.FullName;
    }

    private static void AddType(Need need, TypeReference type)
    {
        string name = TypeKey(type);
        if (name.Length == 0) return;
        need.Types.Add(name);
        var decl = type.DeclaringType;
        int guard = 0;
        while (decl != null && guard++ < 32)
        {
            need.Types.Add(TypeKey(decl));
            decl = decl.DeclaringType;
        }
    }

    private static bool HasAttribute(ICustomAttributeProvider provider, params string[] names)
        => provider.CustomAttributes.Any(a => names.Contains(a.AttributeType.FullName, StringComparer.Ordinal));

    private static void AddNonSerialized(FieldDefinition field)
    {
        var module = field.Module;
        var attrType = new TypeReference("System", "NonSerializedAttribute", module, module.TypeSystem.CoreLibrary);
        var ctor = new MethodReference(".ctor", module.TypeSystem.Void, attrType) { HasThis = true };
        field.CustomAttributes.Add(new CustomAttribute(ctor));
    }

    private static void ScanPlugin()
    {
        if (_scanned) return;
        _scanned = true;
        Needs.Clear();
        string plugin = Path.Combine(Paths.PluginPath, "LilithBridge.dll");
        if (!File.Exists(plugin))
        {
            Log.LogWarning($"Publicizer: plugin not found at {plugin}; nothing to publicize.");
            return;
        }
        try
        {
            using var asm = AssemblyDefinition.ReadAssembly(plugin, new ReaderParameters
            {
                ReadSymbols = false, ReadingMode = ReadingMode.Deferred, InMemory = true
            });
            foreach (var typeRef in asm.MainModule.GetTypeReferences())
            {
                string asmName = ScopeName(typeRef);
                if (!Target(asmName)) continue;
                if (!Needs.TryGetValue(asmName, out var need)) Needs[asmName] = need = new Need();
                AddType(need, typeRef);
            }
            foreach (var member in asm.MainModule.GetMemberReferences())
            {
                var decl = member.DeclaringType;
                if (decl == null) continue;
                string asmName = ScopeName(decl);
                if (!Target(asmName)) continue;
                if (!Needs.TryGetValue(asmName, out var need)) Needs[asmName] = need = new Need();
                string typeName = TypeKey(decl);
                AddType(need, decl);
                if (member is FieldReference field)
                {
                    if (!need.Fields.TryGetValue(typeName, out var fields))
                        need.Fields[typeName] = fields = new HashSet<string>(StringComparer.Ordinal);
                    fields.Add(field.Name);
                }
                else if (member is MethodReference method)
                {
                    if (!need.Methods.TryGetValue(typeName, out var methods))
                        need.Methods[typeName] = methods = new HashSet<string>(StringComparer.Ordinal);
                    methods.Add(method.Name);
                }
            }
            foreach (var kv in Needs)
                Log.LogInfo($"Publicizer: {kv.Key}: types={kv.Value.Types.Count} fields={kv.Value.FieldCount} methods={kv.Value.MethodCount}");
        }
        catch (Exception error)
        {
            Log.LogError($"Publicizer: failed to scan {plugin}: {error}");
        }
    }

    public static IEnumerable<string> TargetDLLs
    {
        get
        {
            ScanPlugin();
            var names = new List<string>();
            foreach (var name in TargetAssemblies)
            {
                try
                {
                    string path = Path.Combine(Paths.ManagedPath, name + ".dll");
                    if (File.Exists(path)) names.Add(name + ".dll");
                }
                catch { }
            }
            return names;
        }
    }

    public static void Initialize() => ScanPlugin();

    public static void Patch(AssemblyDefinition assembly)
    {
        string name = assembly.Name.Name;
        if (!Needs.TryGetValue(name, out var need))
        {
            Log.LogInfo($"Publicizer: {name}: no references, skipped");
            return;
        }
        int fieldsMadePublic = 0, methodsMadePublic = 0, typesMadePublic = 0;
        publicize(assembly.MainModule.Types);
        Log.LogInfo($"Publicizer: {name}: publicized types={typesMadePublic} fields={fieldsMadePublic} methods={methodsMadePublic}");
        return;

        void publicize(IEnumerable<TypeDefinition> types)
        {
            foreach (var type in types)
            {
                if (type.Name == "<Module>") continue;
                string fullName = type.FullName;
                bool wantedType = need.Types.Contains(fullName) || need.Fields.ContainsKey(fullName) || need.Methods.ContainsKey(fullName);
                if (wantedType)
                {
                    try
                    {
                        if (type.IsNested) { if (!type.IsNestedPublic) { type.IsNestedPublic = true; typesMadePublic++; } }
                        else if (!type.IsPublic) { type.IsPublic = true; typesMadePublic++; }
                    }
                    catch { }
                }
                need.Fields.TryGetValue(fullName, out var wantedFields);
                need.Methods.TryGetValue(fullName, out var wantedMethods);
                if (wantedFields != null)
                {
                    foreach (var field in type.Fields)
                    {
                        if (!wantedFields.Contains(field.Name) || field.IsPublic) continue;
                        try
                        {
                            // The old IL2CPP interop exposed private fields as properties, which
                            // Unity does NOT serialize. Publicizing a field would make Unity
                            // include it in the serialized layout and can crash scene loading.
                            // Preserve the original layout by marking non-serialized private
                            // fields [NonSerialized] before widening accessibility.
                            bool unitSerialized = HasAttribute(field, "UnityEngine.SerializeField", "UnityEngine.SerializeReference");
                            field.IsPublic = true;
                            if (!unitSerialized && !HasAttribute(field, "System.NonSerializedAttribute"))
                                AddNonSerialized(field);
                            fieldsMadePublic++;
                        }
                        catch { }
                    }
                }
                if (wantedMethods != null)
                {
                    foreach (var method in type.Methods)
                    {
                        if (!wantedMethods.Contains(method.Name) || method.IsPublic) continue;
                        try { method.IsPublic = true; methodsMadePublic++; } catch { }
                    }
                }
                if (type.HasNestedTypes) publicize(type.NestedTypes);
            }
        }
    }

    public static void Finish() { }
}
