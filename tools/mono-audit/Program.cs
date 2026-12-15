// Mono.Cecil audit + build comparison for the LilithBridge Mono plugin.
//
//   mono-audit audit <plugin.dll> --game-managed <dir> --corlibs <dir> --bepinex-core <dir>
//                     [--publicized <dir>] [--expected-nonpublic 19]
//   mono-audit compare <a.dll> <b.dll> [--pdb-a <a.pdb> --pdb-b <b.pdb>]
//
// audit: resolves every game/engine member reference in the built plugin against the
//        game's ORIGINAL (non-publicized) assemblies and reports missing members,
//        non-public field refs (must be 0) and non-public methods/accessors/types
//        (the runtime publicizer's responsibility; expected 19 for this port).
// compare: explains a hash difference between two builds (MVID, IL body hashes,
//        type order, PDB document names).

using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;

static class Program
{
    static int Main(string[] args)
    {
        if (args.Length == 0) { Usage(); return 2; }
        return args[0] switch
        {
            "audit" => Audit(args.Skip(1).ToArray()),
            "compare" => Compare(args.Skip(1).ToArray()),
            _ => Unknown(args[0]),
        };
    }

    static int Unknown(string command) { Console.Error.WriteLine("unknown command: " + command); Usage(); return 2; }

    static void Usage()
    {
        Console.Error.WriteLine("usage:");
        Console.Error.WriteLine("  mono-audit audit <plugin.dll> --game-managed <dir> --corlibs <dir> --bepinex-core <dir> [--publicized <dir>] [--expected-nonpublic 19]");
        Console.Error.WriteLine("  mono-audit compare <a.dll> <b.dll> [--pdb-a <a.pdb> --pdb-b <b.pdb>]");
    }

    static string? Option(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    static string? Tfm(AssemblyDefinition a) =>
        a.CustomAttributes.FirstOrDefault(c => c.AttributeType.Name == "TargetFrameworkAttribute")
            ?.ConstructorArguments[0].Value?.ToString() ?? "?";

    // ------------------------------------------------------------------ audit
    static int Audit(string[] args)
    {
        if (args.Length == 0) { Usage(); return 2; }
        var pluginPath = args[0];
        var gameDir = Option(args, "--game-managed");
        var corlibDir = Option(args, "--corlibs");
        var bepDir = Option(args, "--bepinex-core");
        var publicizedDir = Option(args, "--publicized");
        var expectedNonPublic = int.TryParse(Option(args, "--expected-nonpublic"), out var e) ? e : 19;
        if (gameDir == null || corlibDir == null || bepDir == null)
        {
            Console.Error.WriteLine("audit: --game-managed, --corlibs and --bepinex-core are required");
            return 2;
        }

        // Resolver order matters: the ORIGINAL game Managed folder must come first,
        // so non-public members are measured against the real game assembly, not
        // against the publicized build-time copy.
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(gameDir);
        resolver.AddSearchDirectory(corlibDir);
        resolver.AddSearchDirectory(bepDir);
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(pluginPath))!);
        if (publicizedDir != null) resolver.AddSearchDirectory(publicizedDir);

        var plugin = AssemblyDefinition.ReadAssembly(pluginPath, new ReaderParameters { AssemblyResolver = resolver });
        Console.WriteLine("Plugin: " + plugin.FullName + " TFM=" + Tfm(plugin) + " size=" + new FileInfo(pluginPath).Length);
        var baseType = plugin.MainModule.Types.FirstOrDefault(t => t.Name == "Plugin");
        Console.WriteLine("Plugin type base: " + baseType?.BaseType?.FullName);
        foreach (var ca in baseType?.CustomAttributes ?? Enumerable.Empty<CustomAttribute>())
            Console.WriteLine("  attr " + ca.AttributeType.FullName + "(" + string.Join(",", ca.ConstructorArguments.Select(a => a.Value)) + ")");
        var monos = plugin.MainModule.Types.Where(t => t.BaseType?.FullName == "UnityEngine.MonoBehaviour").Select(t => t.FullName).ToList();
        Console.WriteLine("MonoBehaviour types in plugin: " + string.Join(", ", monos));

        var gameAssemblies = new HashSet<string>(StringComparer.Ordinal)
        {
            "Assembly-CSharp", "Assembly-CSharp-firstpass", "Unity.TextMeshPro", "spine-csharp", "spine-unity",
            "BehaviorDesigner.Runtime", "UnityEngine", "UnityEngine.CoreModule", "UnityEngine.UIModule",
            "UnityEngine.TextRenderingModule", "UnityEngine.IMGUIModule", "UnityEngine.InputLegacyModule",
            "UnityEngine.ImageConversionModule", "UnityEngine.AudioModule", "UnityEngine.Physics2DModule", "UnityEngine.UI",
        };
        int totalGame = 0, missing = 0, nonPublic = 0, nonPublicTypes = 0;
        int fieldRefs = 0, nonPublicFields = 0, nonPublicMethods = 0, nonPublicAccessors = 0, nonPublicProperties = 0, nonPublicEvents = 0;
        var missingList = new SortedDictionary<string, int>();
        var nonPublicList = new SortedDictionary<string, int>();
        var nonPublicFieldList = new SortedDictionary<string, int>();
        var byAsm = new SortedDictionary<string, int>();

        foreach (var mr in plugin.MainModule.GetMemberReferences())
        {
            string? asmName = null;
            try
            {
                if (mr.DeclaringType?.Scope is AssemblyNameReference anr) asmName = anr.Name;
                else if (mr.DeclaringType?.Scope is ModuleDefinition md) asmName = md.Assembly.Name.Name;
                else if (mr.DeclaringType != null) asmName = mr.DeclaringType.Resolve()?.Module.Assembly.Name.Name;
            }
            catch { }
            if (asmName == null || !gameAssemblies.Contains(asmName)) continue;
            totalGame++;
            byAsm[asmName] = byAsm.TryGetValue(asmName, out var bc) ? bc + 1 : 1;
            try
            {
                var resolved = mr.Resolve();
                if (resolved == null)
                {
                    missing++;
                    var key = asmName + " :: " + mr.DeclaringType?.FullName + "::" + mr.Name;
                    missingList[key] = missingList.TryGetValue(key, out var c) ? c + 1 : 1;
                    continue;
                }
                var declaring = resolved.DeclaringType;
                bool typePublic = declaring != null && (declaring.IsPublic || declaring.IsNestedPublic);
                string kind;
                bool memberPublic;
                if (resolved is FieldDefinition fd) { fieldRefs++; kind = "field"; memberPublic = fd.IsPublic; }
                else if (resolved is MethodDefinition md2)
                {
                    bool accessor = md2.Name.StartsWith("get_", StringComparison.Ordinal) || md2.Name.StartsWith("set_", StringComparison.Ordinal)
                        || md2.Name.StartsWith("add_", StringComparison.Ordinal) || md2.Name.StartsWith("remove_", StringComparison.Ordinal);
                    kind = accessor ? "accessor" : "method";
                    memberPublic = md2.IsPublic;
                }
                else if (resolved is PropertyDefinition pd) { kind = "property"; memberPublic = (pd.GetMethod?.IsPublic ?? false) || (pd.SetMethod?.IsPublic ?? false); }
                else if (resolved is EventDefinition ed) { kind = "event"; memberPublic = (ed.AddMethod?.IsPublic ?? false); }
                else { kind = "other"; memberPublic = true; }
                if (!typePublic || !memberPublic)
                {
                    nonPublic++;
                    if (!typePublic) nonPublicTypes++;
                    var key = asmName + " :: " + (declaring?.FullName ?? mr.DeclaringType?.FullName) + "::" + mr.Name + " [" + kind + (typePublic ? "" : ", type-nonpublic") + "]";
                    nonPublicList[key] = nonPublicList.TryGetValue(key, out var c2) ? c2 + 1 : 1;
                    if (kind == "field") { nonPublicFields++; nonPublicFieldList[key] = nonPublicFieldList.TryGetValue(key, out var cf) ? cf + 1 : 1; }
                    else if (kind == "accessor") nonPublicAccessors++;
                    else if (kind == "method") nonPublicMethods++;
                    else if (kind == "property") nonPublicProperties++;
                    else if (kind == "event") nonPublicEvents++;
                }
            }
            catch (Exception ex)
            {
                missing++;
                var key = asmName + " :: " + mr.DeclaringType?.FullName + "::" + mr.Name + " [ERR " + ex.GetType().Name + "]";
                missingList[key] = missingList.TryGetValue(key, out var c3) ? c3 + 1 : 1;
            }
        }

        Console.WriteLine($"Game API member refs: total={totalGame} missing={missing} nonPublic={nonPublic} (typesNonPublic={nonPublicTypes})");
        Console.WriteLine($"Game field refs: total={fieldRefs} nonPublicFields={nonPublicFields}");
        Console.WriteLine($"Non-public breakdown: fields={nonPublicFields} methods={nonPublicMethods} accessors={nonPublicAccessors} properties={nonPublicProperties} events={nonPublicEvents} typeNonPublicRows={nonPublicTypes}");
        Console.WriteLine("By assembly: " + string.Join(", ", byAsm.Select(kv => kv.Key + "=" + kv.Value)));
        Console.WriteLine("--- MISSING game/engine members ---");
        foreach (var kv in missingList) Console.WriteLine($"{kv.Value,3} x {kv.Key}");
        Console.WriteLine("--- NON-PUBLIC FIELDS (must be 0 on the Mono build) ---");
        foreach (var kv in nonPublicFieldList) Console.WriteLine($"{kv.Value,3} x {kv.Key}");
        Console.WriteLine("--- NON-PUBLIC game members (methods/properties/types; runtime publicizer required) ---");
        foreach (var kv in nonPublicList) Console.WriteLine($"{kv.Value,3} x {kv.Key}");
        Console.WriteLine("--- Assembly refs ---");
        var forbidden = new[] { "Il2CppInterop", "Il2Cppmscorlib", "Il2CppSystem", "BepInEx.Unity.IL2CPP", "BepInEx.Core", "BepInEx.Unity.Common" };
        var badRefs = new List<string>();
        foreach (var r in plugin.MainModule.AssemblyReferences)
        {
            Console.WriteLine("  " + r.FullName);
            if (forbidden.Any(f => r.Name.StartsWith(f, StringComparison.OrdinalIgnoreCase))) badRefs.Add(r.Name);
        }

        var failures = new List<string>();
        if (missing != 0) failures.Add($"missing game/engine members = {missing} (expected 0)");
        if (nonPublicFields != 0) failures.Add($"non-public field refs = {nonPublicFields} (expected 0)");
        if (nonPublic != expectedNonPublic) failures.Add($"non-public game members = {nonPublic} (expected {expectedNonPublic})");
        if (badRefs.Count != 0) failures.Add("forbidden IL2CPP/BepInEx6 assembly refs: " + string.Join(", ", badRefs));
        Console.WriteLine("--- Verdict ---");
        if (failures.Count == 0)
        {
            Console.WriteLine($"PASS: missing=0, nonPublicFields=0, nonPublicMethodsAndTypes={nonPublic} (expected {expectedNonPublic}), Il2CppInteropRefs=0");
            return 0;
        }
        foreach (var f in failures) Console.WriteLine("FAIL: " + f);
        return 1;
    }

    // ---------------------------------------------------------------- compare
    static int Compare(string[] args)
    {
        if (args.Length < 2) { Usage(); return 2; }
        var aPath = args[0];
        var bPath = args[1];
        var pdbA = Option(args, "--pdb-a");
        var pdbB = Option(args, "--pdb-b");

        static (string Mvid, List<string> Types, Dictionary<string, string> Methods, int MemberRefs, int TypeRefs, List<string> AsmRefs) Describe(string path)
        {
            var a = AssemblyDefinition.ReadAssembly(path);
            var types = a.MainModule.Types.Select(t => t.FullName).ToList();
            var methods = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var t in a.MainModule.Types)
                foreach (var m in t.Methods)
                {
                    string il;
                    if (m.HasBody)
                    {
                        using var ms = new MemoryStream();
                        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                            foreach (var ins in m.Body.Instructions) w.Write(ins.ToString());
                        il = Convert.ToHexString(SHA256.HashData(ms.ToArray()));
                    }
                    else il = "no-body";
                    // Include the method signature so overloads cannot alias each other.
                    methods[t.FullName + "::" + m.FullName] = il + "|" + m.Attributes;
                }
            var mrefs = a.MainModule.GetMemberReferences().Count();
            var trefs = a.MainModule.GetTypeReferences().Count();
            var refs = a.MainModule.AssemblyReferences.Select(r => r.FullName).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var mvid = a.MainModule.Mvid.ToString();
            a.Dispose();
            return (mvid, types, methods, mrefs, trefs, refs);
        }

        var da = Describe(aPath);
        var db = Describe(bPath);
        Console.WriteLine($"A: {aPath} size={new FileInfo(aPath).Length} MVID={da.Mvid}");
        Console.WriteLine($"B: {bPath} size={new FileInfo(bPath).Length} MVID={db.Mvid}");
        Console.WriteLine($"Types: A={da.Types.Count} B={db.Types.Count} orderEqual={da.Types.SequenceEqual(db.Types)}");
        Console.WriteLine($"Methods: A={da.Methods.Count} B={db.Methods.Count}");
        var onlyA = da.Methods.Keys.Except(db.Methods.Keys).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var onlyB = db.Methods.Keys.Except(da.Methods.Keys).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var ilDiff = da.Methods.Keys.Intersect(db.Methods.Keys).Where(k => da.Methods[k] != db.Methods[k]).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Console.WriteLine($"Methods only in A={onlyA.Count} only in B={onlyB.Count} IL/signature differs={ilDiff.Count}");
        foreach (var x in onlyA.Take(10)) Console.WriteLine("  onlyA: " + x);
        foreach (var x in onlyB.Take(10)) Console.WriteLine("  onlyB: " + x);
        foreach (var x in ilDiff.Take(10)) Console.WriteLine("  ilDiff: " + x);
        Console.WriteLine($"MemberRefs: A={da.MemberRefs} B={db.MemberRefs}; TypeRefs: A={da.TypeRefs} B={db.TypeRefs}");
        Console.WriteLine($"AssemblyRefs equal={da.AsmRefs.SequenceEqual(db.AsmRefs)}");
        if (!da.AsmRefs.SequenceEqual(db.AsmRefs))
        {
            foreach (var x in da.AsmRefs.Except(db.AsmRefs)) Console.WriteLine("  onlyA ref: " + x);
            foreach (var x in db.AsmRefs.Except(da.AsmRefs)) Console.WriteLine("  onlyB ref: " + x);
        }

        if (pdbA != null && pdbB != null)
        {
            var docsA = PdbDocuments(pdbA);
            var docsB = PdbDocuments(pdbB);
            Console.WriteLine($"PDB documents: A={docsA.Count} B={docsB.Count}");
            foreach (var d in docsA.Except(docsB).OrderBy(x => x, StringComparer.Ordinal)) Console.WriteLine("  doc onlyA: " + d);
            foreach (var d in docsB.Except(docsA).OrderBy(x => x, StringComparer.Ordinal)) Console.WriteLine("  doc onlyB: " + d);
        }
        return 0;
    }

    static List<string> PdbDocuments(string pdbPath)
    {
        using var fs = File.OpenRead(pdbPath);
        using var provider = System.Reflection.Metadata.MetadataReaderProvider.FromPortablePdbStream(
            fs, System.Reflection.Metadata.MetadataStreamOptions.LeaveOpen);
        var reader = provider.GetMetadataReader();
        var docs = new List<string>();
        foreach (var handle in reader.Documents)
        {
            var doc = reader.GetDocument(handle);
            docs.Add(reader.GetString(doc.Name));
        }
        docs.Sort(StringComparer.Ordinal);
        return docs;
    }
}
