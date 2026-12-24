#requires -Version 7.2
# Compile production installer sources with an offline test entry point. No game, account or network.
param([Parameter(Mandatory)][string]$CecilPath, [string]$ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
$work=Join-Path ([IO.Path]::GetFullPath($ScratchRoot, $PWD.Path)) ('download-test-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $work
$probe=Join-Path $work 'OfflineDownloadsCheck.cs'
$exe=Join-Path $work 'Check.exe'
@'
using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Linq;
using System.Collections.Generic;
using LilithSetup;
using Batch = LilithSetup.TrustedDownloads.Batch;

class OfflineDownloadsCheck
{
    static int checks;
    static void Check(bool ok, string what)
    { if (!ok) throw new Exception(what); checks++; }
    static void Throws<T>(Action action) where T:Exception
    { try { action(); } catch(T) { checks++; return; } throw new Exception("Missing "+typeof(T).Name); }
    static readonly DownloadSpec file = new DownloadSpec("fixture.whl","https://files.pythonhosted.org/packages/ab/fixture.whl",
        3, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", "files.pythonhosted.org");
    static readonly CancellationToken none = CancellationToken.None;
    static readonly List<string> notices = new List<string>();
    static void Simulate(Batch batch, string expected, string faults)
    {
        var events = new List<string>();
        var path = batch.Fetch(file, (spec, timeout) => {
            int index = events.Count;
            events.Add((spec == file ? "O" : "M") + timeout/1000);
            switch (faults[index]) {
                case 'T': throw new WebException("timeout", WebExceptionStatus.Timeout);
                case 'N': throw new WebException("dns", WebExceptionStatus.NameResolutionFailure);
                case '4': throw new WebException("missing", WebExceptionStatus.ProtocolError);
                case 'P': throw new SetupException("LBWIZ_DOWNLOAD_BAD_PREFIX");
                case 'S': throw new SetupException("LBWIZ_DOWNLOAD_SOURCE_REFUSED");
                case 'H': throw new SetupException("LBWIZ_DOWNLOAD_INTEGRITY_FAILED");
                case 'Y': return "success";
                default: throw new Exception("Unexpected attempt");
            }
        },(message,done,total)=>notices.Add(message),none);
        Check(String.Join(",",events)==expected,"Wrong source order "+String.Join(",",events));
        Check(path=="success","No successful source");
    }
    class FailingStream : MemoryStream
    {
        public override int Read(byte[] data,int offset,int count) { throw new IOException("network read"); }
        public override void Write(byte[] data,int offset,int count) { throw new IOException("disk write"); }
    }
    static void Copy(Stream source, Stream target, long start)
    { TrustedDownloads.CopyResponse(source,target,start,file,"test",null,none); }
    static int Main(string[] args)
    {
        string root=args[0], setup=args[1];
        var wheels = TrustedDownloads.Wheels(Path.Combine(setup,"optional-recall/wheels.lock.json"));
        var model = TrustedDownloads.Model(Path.Combine(setup,"model-manifest.json"));
        Check(wheels.Count==34 && model.Count==11,"Manifest count");
        foreach(var locked in wheels.Concat(model)) {
            var sources = TrustedDownloads.Sources(locked).ToList();
            Check(sources.Count==2 && sources[1]==locked,"Official fallback");
            var mirror=sources[0];
            Check(mirror.Hash==locked.Hash && mirror.Bytes==locked.Bytes && mirror.Name==locked.Name,"Identity changed");
            TrustedDownloads.ValidateUri(new Uri(mirror.Url),mirror);
            Throws<SetupException>(()=>TrustedDownloads.ValidateUri(new Uri("http://"+new Uri(mirror.Url).Host+"/x"),mirror));
            Throws<SetupException>(()=>TrustedDownloads.ValidateUri(new Uri("https://untrusted.example/x"),mirror));
        }
        var batch=new Batch();
        Simulate(batch,"M12,O12","4Y");
        Simulate(batch,"M12,O12","SY");
        Simulate(batch,"M12,O12","HY");
        Simulate(batch,"M12,O12","TY");
        Simulate(batch,"M12,O12","NY");
        var torch=wheels.Single(w=>new Uri(w.Url).Host.EndsWith("pytorch.org",StringComparison.Ordinal));
        var sjtu=TrustedDownloads.Sources(torch).First();
        const string path="/pytorch-wheels/cpu/torch-2.8.0%2Bcpu-cp312-cp312-win_amd64.whl";
        const string relay="https://ftp.sjtu.edu.cn"+path;
        TrustedDownloads.ValidateUri(new Uri(relay),sjtu);
        TrustedDownloads.ValidateUri(new Uri("https://s3.jcloud.sjtu.edu.cn/899a892efef34b1b944a19981040f55b-oss01"+path),sjtu);
        foreach(string invalidRelay in new[]{"http://ftp.sjtu.edu.cn"+path,"https://ftp.sjtu.edu.cn:8443"+path,relay+"?url=foo",
            relay+"#x",relay+".tmp","https://ftp.sjtu.edu.cn/other"+path,"https://ftp.sjtu.edu.cn.example"+path})
            Throws<SetupException>(()=>TrustedDownloads.ValidateUri(new Uri(invalidRelay),sjtu));
        Throws<SetupException>(()=>TrustedDownloads.ValidateUri(new Uri(relay),torch));
        Throws<SetupException>(()=>TrustedDownloads.ValidateUri(new Uri(relay),TrustedDownloads.Sources(model.First()).First()));
        var wrongHash=new DownloadSpec(sjtu.Name,sjtu.Url,sjtu.Bytes,new string('0',64),sjtu.Hosts);
        Throws<SetupException>(()=>TrustedDownloads.ValidateUri(new Uri(relay),wrongHash));
        string first=batch.Fetch(torch,(src,timeout)=>new Uri(src.Url).Host,null,none);
        Check(first=="mirrors.sjtug.sjtu.edu.cn","Other mirror penalized");
        Simulate(new Batch(),"M12","Y");
        for(int i=0;i<4;i++) Simulate(batch,"O12","Y");
        Simulate(batch,"M12","Y");
        Simulate(batch,"M12,O12","TY");
        Simulate(batch,"M12,O12","TY");
        Simulate(batch,"O12,M12","TY");
        Simulate(batch,"M12","Y");
        Simulate(batch,"M12,O12,M45","T4Y");
        Simulate(batch,"M12,O12,O45","4PY");
        Check(notices.Any(n=>n.Contains("mirrors.tuna.tsinghua.edu.cn") && n.Contains("files.pythonhosted.org") && n.Contains("超时")),"No fallback explanation");
        int tries=0;
        Throws<WebException>(()=>batch.Fetch(file,(f,t)=>{tries++;throw new WebException("down",WebExceptionStatus.Timeout);},null,none));
        Check(tries==4,"Unbounded retry");
        var token = new CancellationTokenSource();
        Throws<OperationCanceledException>(()=>batch.Fetch(file,(f,t)=>{token.Cancel();throw new WebException("stop");},null,token.Token));
        Throws<IOException>(()=>batch.Fetch(file,(f,t)=>{throw new IOException("disk");},null,none));
        int single=0;
        Throws<WebException>(()=>batch.Fetch(TrustedDownloads.Python,(f,t)=>{
            single++; Check(t==45000,"Single origin timeout"); throw new WebException("down",WebExceptionStatus.Timeout);
        },null,none));
        Check(single==2,"Single origin retry limit");
        var partial=new MemoryStream();
        Throws<WebException>(()=>Copy(new MemoryStream(new byte[]{97,98}),partial,0));
        Check(partial.Length==2,"Lost partial download");
        Copy(new MemoryStream(new byte[]{99}),partial,2);
        Check(partial.ToArray().SequenceEqual(new byte[]{97,98,99}),"Wrong resume");
        Throws<WebException>(()=>Copy(new FailingStream(),partial,0));
        Throws<IOException>(()=>Copy(new MemoryStream(new byte[]{97}),new FailingStream(),0));
        Throws<SetupException>(()=>Copy(new MemoryStream(new byte[4]),new MemoryStream(),0));
        var offline=Path.Combine(root,"manual");
        Directory.CreateDirectory(offline);
        string bad=Path.Combine(offline,file.Name), good=Path.Combine(root,file.Name);
        File.WriteAllText(bad,"zzz");
        File.WriteAllText(good,"abc");
        Check(TrustedDownloads.Acquire(file,root,offline,false,null,none)==good,"Missed valid cache");
        Check(File.ReadAllText(bad)=="zzz","Modified supplied file");
        Throws<SetupException>(()=>TrustedDownloads.Acquire(file,offline,"",false,null,none));
        string part=good+".part";
        File.Move(good,part);
        File.WriteAllText(good,"bad");
        Check(TrustedDownloads.FindResource(file,root,offline,"","wheelhouse")==part &&
            File.ReadAllText(good)=="bad" && File.Exists(part),"Preview moved a complete part");
        using(var busy=File.Open(part,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            Check(TrustedDownloads.FindResource(file,root,offline,"","wheelhouse")==null,"Preview accepted an active write");
        Check(TrustedDownloads.Acquire(file,root,offline,false,null,none,"","wheelhouse")==good &&
            TrustedDownloads.Matches(good,file) && !File.Exists(part),"Offline resource did not promote a verified part");
        File.Move(good,part);
        Check(TrustedDownloads.Acquire(file,root,offline,false,null,none)==good &&
            TrustedDownloads.Matches(good,file) && !File.Exists(part),"Direct offline acquisition missed a verified part");
        File.Move(good,bad+".part");
        foreach(string damaged in new[]{"ab","abd","abcd"}) {
            File.WriteAllText(part,damaged);
            Check(TrustedDownloads.FindResource(file,root,offline,"","wheelhouse")==null,"Invalid part counted");
            Throws<SetupException>(()=>TrustedDownloads.Acquire(file,root,offline,false,null,none));
            Check(!File.Exists(good) && File.ReadAllText(part)==damaged && File.ReadAllText(bad+".part")=="abc","Invalid part promoted or supplied file moved");
        }
        Console.WriteLine("PASS "+checks+" checks, 45 mirror mappings, no downloads");
        return 0;
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding utf8
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$facade=Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\netstandard\v4.0_2.0.0.0__cc7b13ffcd2ddd51\netstandard.dll'
$sources=@(Get-ChildItem -LiteralPath "$repo/tools/installer-source/src" -File -Filter '*.cs' | ForEach-Object { $_.FullName })
Copy-Item -LiteralPath $CecilPath -Destination "$work/Mono.Cecil.dll"
& $compiler /nologo /codepage:65001 /langversion:5 /target:exe /main:OfflineDownloadsCheck /platform:x64 /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "/reference:$facade" "/reference:$work/Mono.Cecil.dll" "/out:$exe" $probe @sources
if ($LASTEXITCODE) { throw 'Installer test compilation failed.' }
& $exe $work "$repo/tools/setup"
if ($LASTEXITCODE) { throw 'Installer download test failed.' }
