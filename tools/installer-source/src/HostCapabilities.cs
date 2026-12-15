using System;using System.IO;using System.Linq;using System.Text;using System.Collections.Generic;using System.Security.Cryptography;using Mono.Cecil;
namespace LilithSetup {
 public sealed class HostCapabilityReport {
  public string State="PendingPreparation", GameVersion, Detail, Runtime="Unknown", ProfileId="", LoaderState="";
  public bool BasicHost, LoaderPresent, PluginCurrent, InteropFresh, ContractPassed, CanInstall;
  public readonly List<string> Missing=new List<string>(), ContractFailures=new List<string>(), Warnings=new List<string>(), LoaderConflicts=new List<string>();
 }
 public static class HostCapabilities {
  // Runtime detection (task-13): Mono (Unity 2021.3 Mono player: Lilith_Data/Managed + MonoBleedingEdge,
  // no GameAssembly/metadata) vs legacy IL2CPP. The v0.5.2-beta release is Mono-only; IL2CPP games are
  // still recognized but refused with an explicit "use the v0.5.1 installer" message.
  public static string DetectRuntime(string raw){
   try{string game=SetupCore.SafePath(raw,null);SetupCore.NoReparse(game);
    bool il2cpp=File.Exists(P(game,"GameAssembly.dll"))||File.Exists(P(game,"Lilith_Data/il2cpp_data/Metadata/global-metadata.dat"));
    bool mono=File.Exists(P(game,"Lilith_Data/Managed/Assembly-CSharp.dll"))&&(File.Exists(P(game,"MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll"))||File.Exists(P(game,"Lilith_Data/Managed/mscorlib.dll")));
    if(il2cpp&&mono)return "Ambiguous"; if(mono)return "Mono"; if(il2cpp)return "Il2Cpp"; return "Unknown";
   }catch{return "Unknown";}}
  static bool MonoIdentity(string path){
   try{using(var a=AssemblyDefinition.ReadAssembly(path,new ReaderParameters{ReadSymbols=false,ReadingMode=ReadingMode.Deferred,InMemory=true})){
    var wanted=new HashSet<string>{"LilithStateManager","DialogueManager","DialogueNode"};foreach(var t in Types(a.MainModule.Types))wanted.Remove(t.Name);return wanted.Count==0;}
   }catch{return false;}}
  public static bool BasicHostMatches(string raw){try{string game=SetupCore.SafePath(raw,null);SetupCore.NoReparse(game);
   bool common=Pe64(P(game,"Lilith.exe"))&&File.Exists(P(game,"UnityPlayer.dll"));
   bool il2cpp=Pe64(P(game,"GameAssembly.dll"))&&NativeLilithIdentity(P(game,"Lilith_Data/il2cpp_data/Metadata/global-metadata.dat"));
   bool mono=File.Exists(P(game,"Lilith_Data/Managed/Assembly-CSharp.dll"))&&(File.Exists(P(game,"MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll"))||File.Exists(P(game,"Lilith_Data/Managed/mscorlib.dll")));
   return common&&(il2cpp||mono);}catch{return false;}}
  public static bool IsNamedBridge(string path){try{using(var a=AssemblyDefinition.ReadAssembly(path,new ReaderParameters{ReadSymbols=false,ReadingMode=ReadingMode.Deferred,InMemory=true}))return a.Name.Name=="LilithBridge";}catch{return false;}}
  static bool NativeLilithIdentity(string path){var data=File.ReadAllBytes(path);if(data.Length<200||BitConverter.ToUInt32(data,0)!=0xFAB11BAFu||BitConverter.ToInt32(data,4)!=31)return false;int strings=BitConverter.ToInt32(data,24),size=BitConverter.ToInt32(data,28),types=BitConverter.ToInt32(data,160),bytes=BitConverter.ToInt32(data,164);if(strings<0||size<1||strings>data.Length-size||types<0||bytes<0||bytes%88!=0||types>data.Length-bytes)return false;var wanted=new HashSet<string>{"LilithStateManager","DialogueManager","DialogueNode"};for(int p=types;p<types+bytes;p+=88){int ix=BitConverter.ToInt32(data,p);if(ix<0||ix>=size)continue;int end=Array.IndexOf<byte>(data,0,strings+ix,size-ix);if(end<0||end-strings-ix>512)continue;wanted.Remove(Encoding.UTF8.GetString(data,strings+ix,end-strings-ix));}return wanted.Count==0;}
  static string P(string a,string b){string p=SetupCore.SafePath(b,a);SetupCore.Require(SetupCore.Inside(a,p,false),"LBINSTALL_HOST_PATH_ESCAPES");SetupCore.NoReparse(p);return p;}
  static bool Pe64(string p){if(!File.Exists(p))return false;SetupCore.NoReparse(p);byte[] held;if(SetupCore.TryReadExclusive(p,out held)){using(var s=new MemoryStream(held))return Pe64Stream(s);}using(var s=File.OpenRead(p))return Pe64Stream(s);}
  static bool Pe64Stream(Stream s){using(var b=new BinaryReader(s)){if(s.Length<256||b.ReadUInt16()!=0x5a4d)return false;s.Position=60;int at=b.ReadInt32();if(at<64||at>s.Length-26)return false;s.Position=at;return b.ReadUInt32()==0x4550&&b.ReadUInt16()==0x8664;}}
  static string T(TypeReference t){var g=t as GenericParameter;if(g!=null)return (g.Type==GenericParameterType.Method?"!!":"!")+g.Position;var a=t as ArrayType;if(a!=null)return T(a.ElementType)+"["+new string(',',a.Rank-1)+"]";var by=t as ByReferenceType;if(by!=null)return T(by.ElementType)+"&";var pt=t as PointerType;if(pt!=null)return T(pt.ElementType)+"*";var gi=t as GenericInstanceType;if(gi!=null)return T(gi.ElementType)+"<"+String.Join(",",gi.GenericArguments.Select(T))+">";return t.FullName;}
  static string Sig(MethodReference m){return (m.HasThis?"instance ":"static ")+m.Name+"`"+m.GenericParameters.Count+"("+String.Join(",",m.Parameters.Select(x=>T(x.ParameterType)))+")->"+T(m.ReturnType);}
  static string Scope(TypeReference t){var r=t.GetElementType().Scope as AssemblyNameReference;return r==null?"":r.Name;}
  static bool External(string scope){return scope!=""&&scope!="LilithBridge"&&scope!="mscorlib"&&!scope.StartsWith("System",StringComparison.Ordinal)&&scope!="netstandard"&&scope!="Microsoft.CSharp";}
  static IEnumerable<TypeDefinition> Types(IEnumerable<TypeDefinition> source){foreach(var t in source){yield return t;foreach(var n in Types(t.NestedTypes))yield return n;}}
  sealed class Images:IDisposable {
   readonly string game;readonly Dictionary<string,AssemblyDefinition> loaded=new Dictionary<string,AssemblyDefinition>();
   public Images(string root){game=root;}
   public AssemblyDefinition Get(string name){if(!System.Text.RegularExpressions.Regex.IsMatch(name,@"^[A-Za-z0-9_.-]+$"))return null;AssemblyDefinition a;if(loaded.TryGetValue(name,out a))return a;foreach(var dir in new[]{"BepInEx/interop","BepInEx/core","dotnet"}){string p=P(P(game,dir),name+".dll");if(File.Exists(p)){SetupCore.NoReparse(p);a=AssemblyDefinition.ReadAssembly(p,new ReaderParameters{ReadSymbols=false,ReadingMode=ReadingMode.Deferred,InMemory=true});loaded[name]=a;return a;}}return null;}
   public TypeDefinition Type(string assembly,string name){var a=Get(assembly);return a==null?null:Types(a.MainModule.Types).FirstOrDefault(x=>x.FullName==name);}
   public IEnumerable<TypeDefinition> Hierarchy(TypeDefinition t){var seen=new HashSet<string>();for(int i=0;t!=null&&i<32;i++){if(!seen.Add(t.FullName))yield break;yield return t;var b=t.BaseType;t=b==null?null:Type(Scope(b),b.GetElementType().FullName);}}
   public void Dispose(){foreach(var a in loaded.Values)a.Dispose();}
  }
  public static List<string> CheckContract(string plugin,string game){
   var errors=new List<string>();var done=new HashSet<string>();
   using(var host=new Images(game))using(var own=AssemblyDefinition.ReadAssembly(plugin,new ReaderParameters{ReadSymbols=false,ReadingMode=ReadingMode.Deferred,InMemory=true})){
    foreach(var member in own.MainModule.GetMemberReferences()){
     string assembly=Scope(member.DeclaringType);if(!External(assembly))continue;string type=member.DeclaringType.GetElementType().FullName;
     var wanted=member as MethodReference;var field=member as FieldReference;string key=assembly+":"+type+":"+(wanted!=null?Sig(wanted):member.Name);if(!done.Add(key))continue;
     var actual=host.Type(assembly,type);if(actual==null){errors.Add("type missing: "+assembly+"/"+type);continue;}
     bool found=wanted!=null?host.Hierarchy(actual).SelectMany(x=>x.Methods).Any(x=>Sig(x)==Sig(wanted)):field!=null&&host.Hierarchy(actual).SelectMany(x=>x.Fields).Any(x=>x.Name==field.Name&&T(x.FieldType)==T(field.FieldType));
     if(!found)errors.Add("member signature missing: "+key);
    }
    var dialogue=host.Type("Assembly-CSharp","DialogueManager");
    foreach(var spec in new[]{new[]{"AdvanceDialogue"},new[]{"SelectOption","System.Int32"},new[]{"CompleteCurrentNode"},new[]{"CompleteCurrentNodeAfterState"},new[]{"RunPostStateThenComplete","DialogueNode"},new[]{"EndDialogue","System.Boolean"}}){
     if(dialogue==null||!dialogue.Methods.Any(m=>!m.IsStatic&&m.Name==spec[0]&&m.Parameters.Select(x=>T(x.ParameterType)).SequenceEqual(spec.Skip(1))))errors.Add("native continuation signature missing: DialogueManager."+spec[0]+"("+String.Join(",",spec.Skip(1))+")");
    }
    foreach(var type in Types(own.MainModule.Types))foreach(var attribute in type.CustomAttributes.Where(x=>x.AttributeType.FullName=="HarmonyLib.HarmonyPatch")){
     var ht=attribute.ConstructorArguments.Select(x=>x.Value).OfType<TypeReference>().FirstOrDefault();var name=attribute.ConstructorArguments.Select(x=>x.Value).OfType<string>().FirstOrDefault();
     if(ht==null||name==null||!External(Scope(ht)))continue;var target=host.Type(Scope(ht),ht.FullName);var typed=attribute.ConstructorArguments.FirstOrDefault(x=>x.Type.FullName=="System.Type[]").Value as CustomAttributeArgument[];string[] args=typed==null?null:typed.Select(x=>T((TypeReference)x.Value)).ToArray();if(target==null||!host.Hierarchy(target).SelectMany(x=>x.Methods).Any(x=>x.Name==name&&(args==null||x.Parameters.Select(p=>T(p.ParameterType)).SequenceEqual(args))))errors.Add("Harmony target missing: "+ht.FullName+"."+name);
    }
   }
   return errors.Distinct().ToList();
  }
  static void HashFile(ICryptoTransform h,string p){SetupCore.NoReparse(p);using(var s=File.OpenRead(p)){var b=new byte[81920];int n;while((n=s.Read(b,0,b.Length))>0)h.TransformBlock(b,0,n,b,0);}}
  static void HashText(ICryptoTransform h,string text){var b=Encoding.UTF8.GetBytes(text);h.TransformBlock(b,0,b.Length,b,0);}
  public static bool InteropMatchesCurrentGame(string game){return InteropMatchesCurrentGame(game,new List<string>());}
  static bool InteropMatchesCurrentGame(string game,List<string> warnings){
   string marker=P(game,"BepInEx/interop/assembly-hash.txt");if(!File.Exists(marker)){warnings.Add("缺少 BepInEx/interop/assembly-hash.txt。");return false;}
   string actual=File.ReadAllText(marker).Trim();
   if(!System.Text.RegularExpressions.Regex.IsMatch(actual,@"\A[0-9a-fA-F]{32}\z")){warnings.Add("assembly-hash.txt 格式不兼容，预期 32 位十六进制。请检查是否混用了不同构建的 BepInEx。");return false;}
   var versions=new List<string>();
   using(var md5=MD5.Create()){
    HashFile(md5,P(game,"GameAssembly.dll"));string libs=P(game,"BepInEx/unity-libs");if(Directory.Exists(libs))foreach(var f in Directory.EnumerateFiles(libs,"*.dll",SearchOption.TopDirectoryOnly)){HashText(md5,Path.GetFileName(f));HashFile(md5,f);}
    string map=P(game,"BepInEx/DeobfuscationMap.csv.gz");if(File.Exists(map))HashFile(md5,map);
    foreach(var name in new[]{"Il2CppInterop.Generator","Cpp2IL.Core"})using(var a=AssemblyDefinition.ReadAssembly(P(game,"BepInEx/core/"+name+".dll"),new ReaderParameters{ReadSymbols=false,ReadingMode=ReadingMode.Deferred})){versions.Add(name+" "+a.Name.Version);HashText(md5,a.Name.Version.ToString());}
    md5.TransformFinalBlock(new byte[0],0,0);string expected=BitConverter.ToString(md5.Hash).Replace("-","").ToLowerInvariant();
    if(String.Equals(expected,actual,StringComparison.OrdinalIgnoreCase))return true;
    warnings.Add("assembly-hash.txt 与游戏不匹配。预期 "+expected+"，实际 "+actual+"。"+String.Join("，",versions)+"。");return false;
   }
  }
  public static HostCapabilityReport Inspect(string rawGame,string plugin){
   string rt=DetectRuntime(rawGame);
   if(rt=="Il2Cpp")return InspectIl2Cpp(rawGame,plugin);
   if(rt=="Mono"){
    InstallManifest m=null;try{string pkg=Path.GetDirectoryName(Path.GetDirectoryName(plugin));if(!String.IsNullOrEmpty(pkg)&&File.Exists(Path.Combine(pkg,"install-manifest.json")))m=InstallManifest.Load(pkg);}catch{}
    return InspectMono(rawGame,plugin,m);
   }
   if(rt=="Ambiguous"){var r=new HostCapabilityReport{Runtime="Ambiguous",State="NeedsHostReview",Detail="Game directory has both IL2CPP and Mono indicators; mixed/corrupt install."};return r;}
   var miss=new HostCapabilityReport{Runtime="Unknown"};foreach(var f in new[]{"Lilith.exe","UnityPlayer.dll"})if(!File.Exists(P(SetupCore.SafePath(rawGame,null),f)))miss.Missing.Add(f);miss.State=miss.Missing.Count>0?"PendingPreparation":"NeedsHostReview";miss.Detail="Select the game root containing Lilith.exe and complete game data.";return miss;
  }
  public static HostCapabilityReport Inspect(string rawGame,string plugin,InstallManifest m){
   if(m!=null&&m.Runtime=="mono"){
    string rt=DetectRuntime(rawGame);
    if(rt=="Il2Cpp"){var r=InspectIl2Cpp(rawGame,plugin);r.Runtime="Il2Cpp";r.CanInstall=false;r.ContractPassed=false;r.State="Il2CppRequiresLegacyInstaller";r.Detail="This release supports the Mono runtime only. This game directory is IL2CPP: use the v0.5.1 installer (or wait for the game to update to Mono).";r.Missing.Clear();return r;}
    if(rt=="Ambiguous")return new HostCapabilityReport{Runtime="Ambiguous",State="NeedsHostReview",Detail="Game directory has both IL2CPP and Mono indicators; mixed/corrupt install."};
    return InspectMono(rawGame,plugin,m);
   }
   if(m!=null&&m.Runtime!="mono")return InspectIl2Cpp(rawGame,plugin);
   return Inspect(rawGame,plugin);
  }
  static HostCapabilityReport InspectIl2Cpp(string rawGame,string plugin){
   string game=SetupCore.SafePath(rawGame,null);SetupCore.NoReparse(game);var r=new HostCapabilityReport();r.Runtime="Il2Cpp";
   foreach(var f in new[]{"Lilith.exe","GameAssembly.dll","UnityPlayer.dll","Lilith_Data/il2cpp_data/Metadata/global-metadata.dat"})if(!File.Exists(P(game,f)))r.Missing.Add(f);
   if(r.Missing.Count>0){r.Detail="Select the game root containing Lilith.exe and IL2CPP files.";return r;}
   if(!Pe64(P(game,"Lilith.exe"))||!Pe64(P(game,"GameAssembly.dll"))){r.State="ConfirmedIncompatible";r.Detail="The current loader/installer requires x64 PE executables.";return r;}
   using(var s=File.OpenRead(P(game,"Lilith_Data/il2cpp_data/Metadata/global-metadata.dat")))using(var b=new BinaryReader(s)){if(s.Length<8||b.ReadUInt32()!=0xFAB11BAF){r.State="ConfirmedIncompatible";r.Detail="Invalid IL2CPP metadata header.";return r;}}
   if(!NativeLilithIdentity(P(game,"Lilith_Data/il2cpp_data/Metadata/global-metadata.dat"))){r.State="NeedsHostReview";r.Detail="Required Lilith game types or the understood metadata schema could not be identified; no version hash blacklist was used.";return r;}
   r.BasicHost=true;r.GameVersion=System.Diagnostics.FileVersionInfo.GetVersionInfo(P(game,"Lilith.exe")).FileVersion;
   foreach(var f in new[]{"winhttp.dll","doorstop_config.ini","dotnet/coreclr.dll","dotnet/hostpolicy.dll","BepInEx/core/BepInEx.Core.dll","BepInEx/core/BepInEx.Unity.IL2CPP.dll","BepInEx/core/Il2CppInterop.Runtime.dll","BepInEx/core/Il2CppInterop.Generator.dll","BepInEx/core/Cpp2IL.Core.dll"})if(!File.Exists(P(game,f)))r.Missing.Add(f);
   if(r.Missing.Count>0){r.State="NeedsLoader";r.Detail="Prepare the approved loader package. Existing differing files must be preserved.";return r;}r.LoaderPresent=true;
   if(!Pe64(P(game,"winhttp.dll"))||!Pe64(P(game,"dotnet/coreclr.dll"))){r.State="ConfirmedIncompatible";r.Detail="The installed native loader or CoreCLR architecture is not x64.";return r;}
   string config=File.ReadAllText(P(game,"doorstop_config.ini"));if(!System.Text.RegularExpressions.Regex.IsMatch(config,@"(?im)^\s*enabled\s*=\s*true\s*$")||!System.Text.RegularExpressions.Regex.IsMatch(config,@"(?im)^\s*target_assembly\s*=\s*BepInEx[\\/]core[\\/]BepInEx\.Unity\.IL2CPP\.dll\s*$")){r.State="NeedsLoaderConfiguration";r.Detail="Doorstop must be enabled and target the IL2CPP loader. Existing configuration is not overwritten.";return r;}
   bool autoUpdate;string generationReason;
   if(!InteropConfiguration.Read(game,out autoUpdate,out generationReason)){r.State="NeedsInteropConfiguration";r.Detail="Effective IL2CPP generation settings need review: "+generationReason;r.Warnings.Add(r.Detail);return r;}
   if(!File.Exists(P(game,"BepInEx/interop/Assembly-CSharp.dll"))){r.State=autoUpdate?"PendingFirstRun":"InteropGenerationDisabled";r.Detail=autoUpdate?"Start this prepared game once, let the loader generate interop, close it, then recheck.":"Interop is missing and automatic generation is disabled. No settings or caches were removed.";return r;}
   try{r.InteropFresh=InteropMatchesCurrentGame(game,r.Warnings);}catch(Exception e){r.Warnings.Add("无法读取接口哈希或加载器版本，错误类型 "+e.GetType().Name);}
   if(!r.InteropFresh){r.State=autoUpdate?"PendingRegeneration":"InteropGenerationDisabled";r.Detail=autoUpdate?"Generated interfaces are stale. Start the selected game to regenerate, exit, then recheck before installation.":"Generated interfaces are stale and automatic generation is disabled. No settings or caches were removed.";return r;}
   try{r.ContractFailures.AddRange(CheckContract(plugin,game));r.ContractPassed=r.ContractFailures.Count==0;}catch(Exception e){r.State="NeedsHostReview";r.Detail="Current generated interfaces could not be inspected.";r.Warnings.Add(e.GetType().Name);return r;}
   if(!r.ContractPassed){r.State="ConfirmedIncompatible";r.Detail="Current generated interop is missing required plugin interfaces. See exact member failures.";return r;}
   r.State="StaticContractPassed";r.CanInstall=true;r.Detail="Generation association and required static signatures passed; runtime/game behaviour is not yet verified.";return r;
  }
  // ---------------------------------------------------------------------------------------------
  // Mono runtime path (task-13). The new release is Mono-only; interop is never used on Mono.
  // Contract check is split so preview works before the old IL2CPP loader is migrated:
  //   - game/engine members + native continuations + Harmony targets are resolved from
  //     Lilith_Data\Managed (no target BepInEx 5 core needed);
  //   - BepInEx/0Harmony/BCL/companion references are validated by the pinned loader catalog and,
  //     once the loader is ready, by the installed publicizer patcher hash;
  //   - non-public game *fields* are rejected (they must use reflection; field publicization corrupts
  //     Unity serialization); non-public methods/types are allowed via the pinned patcher.
  // ---------------------------------------------------------------------------------------------
  static HostCapabilityReport InspectMono(string rawGame,string plugin,InstallManifest manifest){
   string game=SetupCore.SafePath(rawGame,null);SetupCore.NoReparse(game);
   var r=new HostCapabilityReport{Runtime="Mono",ProfileId="mono-5-5.4.23.6"};
   foreach(var f in new[]{"Lilith.exe","UnityPlayer.dll","Lilith_Data/Managed/Assembly-CSharp.dll"})if(!File.Exists(P(game,f)))r.Missing.Add(f);
   if(r.Missing.Count>0){r.State="PendingPreparation";r.Detail="Select the Mono game root containing Lilith.exe, Lilith_Data/Managed/Assembly-CSharp.dll and MonoBleedingEdge.";return r;}
   if(!Pe64(P(game,"Lilith.exe"))||!Pe64(P(game,"UnityPlayer.dll"))){r.State="ConfirmedIncompatible";r.Detail="The Mono game host is not x64.";return r;}
   if(!MonoIdentity(P(game,"Lilith_Data/Managed/Assembly-CSharp.dll"))){r.State="NeedsHostReview";r.Detail="Required Lilith game types (LilithStateManager, DialogueManager, DialogueNode) were not found in Managed/Assembly-CSharp.dll.";return r;}
   r.BasicHost=true;try{r.GameVersion=System.Diagnostics.FileVersionInfo.GetVersionInfo(P(game,"Lilith.exe")).FileVersion;}catch{r.GameVersion="";}
   InstallManifest m=manifest;
   if(m==null){try{string pkg=Path.GetDirectoryName(Path.GetDirectoryName(plugin));if(!String.IsNullOrEmpty(pkg)&&File.Exists(Path.Combine(pkg,"install-manifest.json")))m=InstallManifest.Load(pkg);}catch(Exception e){r.State="NeedsHostReview";r.Detail="Mono installer manifest/catalog could not be loaded: "+e.Message;return r;}}
   if(m==null||m.Runtime!="mono"){r.State="NeedsHostReview";r.Detail="This installer package does not contain the Mono runtime profile.";return r;}
   MonoLoaderPlan loader;
   try{loader=MonoLoader.Preview(m,game);}catch(Exception e){r.State="NeedsHostReview";r.Detail="Mono loader state could not be inspected: "+e.Message;return r;}
   r.LoaderState=loader.State;r.Warnings.AddRange(loader.Warnings);r.LoaderConflicts.AddRange(loader.Conflicts);
   if(loader.State=="Conflict"){r.State="NeedsHostReview";r.Detail="Loader conflict: "+String.Join("; ",loader.Conflicts.ToArray());return r;}
   bool loaderReady=loader.State=="Current"||loader.State=="NeedsPlugin";r.LoaderPresent=loader.LoaderCurrent;r.PluginCurrent=loader.PluginCurrent;
   List<string> failures;
   try{failures=CheckMonoContract(plugin,game,loader.Profile,loaderReady);}catch(Exception e){r.State="NeedsHostReview";r.Detail="Mono plugin contract could not be inspected.";r.Warnings.Add(e.GetType().Name);return r;}
   r.ContractFailures.AddRange(failures);r.ContractPassed=failures.Count==0;
   if(!r.ContractPassed){r.State="ConfirmedIncompatible";r.Detail="Mono plugin static contract failed; see exact member failures.";return r;}
   r.InteropFresh=true;r.CanInstall=true;r.State="MonoReady";r.Detail="Mono runtime, static contract and loader plan passed (loader state "+loader.State+"); interop is not used on Mono.";return r;
  }
  sealed class MonoImages:IDisposable {
   readonly string managed;readonly Dictionary<string,AssemblyDefinition> loaded=new Dictionary<string,AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);
   public MonoImages(string game){managed=P(game,"Lilith_Data/Managed");}
   public bool Has(string name){return !String.IsNullOrEmpty(name)&&System.Text.RegularExpressions.Regex.IsMatch(name,@"^[A-Za-z0-9_.-]+$")&&File.Exists(Path.Combine(managed,name+".dll"));}
   public AssemblyDefinition Get(string name){if(!Has(name))return null;AssemblyDefinition a;if(loaded.TryGetValue(name,out a))return a;string p=Path.Combine(managed,name+".dll");SetupCore.NoReparse(p);a=AssemblyDefinition.ReadAssembly(p,new ReaderParameters{ReadSymbols=false,ReadingMode=ReadingMode.Deferred,InMemory=true});loaded[name]=a;return a;}
   public TypeDefinition Type(string assembly,string name){var a=Get(assembly);return a==null?null:Types(a.MainModule.Types).FirstOrDefault(x=>x.FullName==name);}
   public IEnumerable<TypeDefinition> Hierarchy(TypeDefinition t){var seen=new HashSet<string>();for(int i=0;t!=null&&i<32;i++){if(!seen.Add(t.FullName))yield break;yield return t;var b=t.BaseType;t=b==null?null:Type(Scope(b),b.GetElementType().FullName);}}
   public void Dispose(){foreach(var a in loaded.Values)a.Dispose();}
  }
  public static List<string> CheckMonoContract(string plugin,string game,MonoLoaderProfile profile,bool loaderReady){
   var errors=new List<string>();var done=new HashSet<string>();int nonPublicMethods=0;
   using(var host=new MonoImages(game))using(var own=AssemblyDefinition.ReadAssembly(plugin,new ReaderParameters{ReadSymbols=false,ReadingMode=ReadingMode.Deferred,InMemory=true})){
    if(own.Name.Name!="LilithBridge")errors.Add("plugin assembly name is not LilithBridge: "+own.Name.Name);
    bool baseOk=false;foreach(var t in Types(own.MainModule.Types))if(t.BaseType!=null&&t.BaseType.FullName=="BepInEx.BaseUnityPlugin"){baseOk=true;break;}
    if(!baseOk)errors.Add("plugin base type is not BepInEx.BaseUnityPlugin (BepInEx 5 Mono)");
    var allowed=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"mscorlib","netstandard","Microsoft.CSharp"};
    foreach(string f in Directory.EnumerateFiles(P(game,"Lilith_Data/Managed"),"*.dll"))allowed.Add(Path.GetFileNameWithoutExtension(f));
    foreach(var kv in profile.TargetSha)if(kv.Key.EndsWith(".dll",StringComparison.OrdinalIgnoreCase))allowed.Add(Path.GetFileNameWithoutExtension(kv.Key));
    var bclSkip=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"mscorlib","netstandard","Microsoft.CSharp","Mono.Posix"};
    foreach(string o in profile.OverlayNames)if(!String.IsNullOrEmpty(o))bclSkip.Add(Path.GetFileNameWithoutExtension(o));
    foreach(var ar in own.MainModule.AssemblyReferences){
     string n=ar.Name;
     if(n.StartsWith("Il2CppInterop",StringComparison.OrdinalIgnoreCase)||n.StartsWith("Il2Cpp",StringComparison.OrdinalIgnoreCase)||n=="BepInEx.Unity.IL2CPP"||n=="BepInEx.Core"||n=="BepInEx.Preloader.Core"||n=="BepInEx.Unity.Common"){errors.Add("IL2CPP runtime reference is not allowed on Mono: "+n);continue;}
     if(!allowed.Contains(n))errors.Add("assembly reference missing from game/target loader/companions: "+n);
    }
    foreach(var member in own.MainModule.GetMemberReferences()){
     string assembly=Scope(member.DeclaringType);if(assembly==""||assembly=="LilithBridge")continue;
     if(bclSkip.Contains(assembly)||assembly.StartsWith("System",StringComparison.OrdinalIgnoreCase)||assembly=="netstandard"||assembly=="Microsoft.CSharp")continue;
     if(!host.Has(assembly))continue; // BepInEx/0Harmony/companions: pinned by catalog, not resolved from Managed
     string type=member.DeclaringType.GetElementType().FullName;var wanted=member as MethodReference;var field=member as FieldReference;
     string key=assembly+":"+type+":"+(wanted!=null?Sig(wanted):member.Name);if(!done.Add(key))continue;
     var actual=host.Type(assembly,type);if(actual==null){errors.Add("type missing: "+assembly+"/"+type);continue;}
     if(field!=null){
      var defs=host.Hierarchy(actual).SelectMany(x=>x.Fields).Where(x=>x.Name==field.Name&&T(x.FieldType)==T(field.FieldType)).ToList();
      if(defs.Count==0){errors.Add("member signature missing: "+key);continue;}
      if(defs.Any(x=>!x.IsPublic))errors.Add("non-public field reference is not allowed on Mono (use reflection; publicizing fields corrupts Unity serialization): "+key);
     } else {
      var defs=host.Hierarchy(actual).SelectMany(x=>x.Methods).Where(x=>Sig(x)==Sig(wanted)).ToList();
      if(defs.Count==0){errors.Add("member signature missing: "+key);continue;}
      if(defs.All(x=>!x.IsPublic))nonPublicMethods++;
     }
    }
    var dialogue=host.Type("Assembly-CSharp","DialogueManager");
    foreach(var spec in new[]{new[]{"AdvanceDialogue"},new[]{"SelectOption","System.Int32"},new[]{"CompleteCurrentNode"},new[]{"CompleteCurrentNodeAfterState"},new[]{"RunPostStateThenComplete","DialogueNode"},new[]{"EndDialogue","System.Boolean"}}){
     if(dialogue==null||!dialogue.Methods.Any(m=>!m.IsStatic&&m.Name==spec[0]&&m.Parameters.Select(x=>T(x.ParameterType)).SequenceEqual(spec.Skip(1))))errors.Add("native continuation signature missing: DialogueManager."+spec[0]+"("+String.Join(",",spec.Skip(1))+")");
    }
    foreach(var type in Types(own.MainModule.Types))foreach(var attribute in type.CustomAttributes.Where(x=>x.AttributeType.FullName=="HarmonyLib.HarmonyPatch")){
     var ht=attribute.ConstructorArguments.Select(x=>x.Value).OfType<TypeReference>().FirstOrDefault();var name=attribute.ConstructorArguments.Select(x=>x.Value).OfType<string>().FirstOrDefault();
     if(ht==null||name==null)continue;string scope=Scope(ht);if(!host.Has(scope))continue;var target=host.Type(scope,ht.FullName);
     var typed=attribute.ConstructorArguments.FirstOrDefault(x=>x.Type.FullName=="System.Type[]").Value as CustomAttributeArgument[];string[] args=typed==null?null:typed.Select(x=>T((TypeReference)x.Value)).ToArray();
     if(target==null||!host.Hierarchy(target).SelectMany(x=>x.Methods).Any(x=>x.Name==name&&(args==null||x.Parameters.Select(p=>T(p.ParameterType)).SequenceEqual(args))))errors.Add("Harmony target missing: "+ht.FullName+"."+name);
    }
    bool patcherPlanned=false;string patcherRel=null,patcherSha=null;
    foreach(var kv in profile.TargetRole)if(kv.Value=="patcher"){patcherPlanned=true;patcherRel=kv.Key;patcherSha=profile.TargetSha[kv.Key];}
    if(!patcherPlanned)errors.Add("Mono loader profile does not define a publicizer patcher");
    else if(loaderReady){
     string p=P(game,patcherRel);string st=InstallerCore.FileState(p);
     if(st!=patcherSha)errors.Add("Mono publicizer patcher missing or mismatched: "+patcherRel);
    }
    if(nonPublicMethods>0&&!patcherPlanned)errors.Add("plugin references non-public game methods but no publicizer patcher is planned");
   }
   return errors.Distinct().ToList();
  }
  public static List<string> CheckMonoContract(string plugin,string game,InstallManifest m){
   var profile=MonoLoaderProfile.Load(m);var plan=MonoLoader.Preview(m,game);bool ready=plan.State=="Current"||plan.State=="NeedsPlugin";
   return CheckMonoContract(plugin,game,profile,ready);
  }
 }
}
