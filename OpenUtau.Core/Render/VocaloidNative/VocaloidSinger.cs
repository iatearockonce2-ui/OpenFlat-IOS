using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Render.VocaloidNative;

internal sealed class VocaloidSinger : USinger, IDisposable
{
    private readonly string id, name, location, voiceType, version;
    private readonly USingerType singerType;
    private readonly int languageId;
    private readonly object sessionLock = new();
    private Vocaloid6Native.VoiceHandle? v6;
    private Vocaloid7Native.VoiceHandle? v7;

    internal VocaloidSinger(string id, string name, string location, USingerType singerType,
        string voiceType, string version, int languageId)
    {
        this.id=id; this.name=name; this.location=location; this.singerType=singerType;
        this.voiceType=voiceType; this.version=version; this.languageId=languageId;
        found=true;
    }

    public override string Id => id;
    public override string Name => name;
    public override USingerType SingerType => singerType;
    public override string BasePath => location;
    public override string Location => location;
    public override string Voice => voiceType;
    public override string Version => version;
    public override string OtherInfo => singerType == USingerType.Vocaloid6 ? "VOCALOID6" : "VOCALOID7";
    public override IList<string> Errors => Array.Empty<string>();
    public override IList<USubbank> Subbanks => Array.Empty<USubbank>();
    internal int NativeLanguageId => languageId;

    public override void EnsureLoaded()
    {
        lock(sessionLock) { if (!Loaded) OpenNoLock(); }
    }
    public override void Reload()
    {
        lock(sessionLock) { CloseNoLock(); OpenNoLock(); }
    }
    private void OpenNoLock()
    {
        if (!OperatingSystem.IsIOS())
            throw new PlatformNotSupportedException("Native VOCALOID rendering is available in the iOS app build.");
        if (singerType == USingerType.Vocaloid6) v6=Vocaloid6Native.OpenVoice(location);
        else v7=Vocaloid7Native.OpenVoice(location, string.IsNullOrWhiteSpace(voiceType)?null:voiceType, -1, languageId);
        loaded=true;
    }
    internal Vocaloid6RenderResult RenderV6(string score)
    {
        lock(sessionLock) { if(v6==null||v6.IsClosed||v6.IsInvalid) OpenNoLock(); return Vocaloid6Native.RenderScore(v6!,score); }
    }
    internal Vocaloid7RenderResult RenderV7(string score)
    {
        lock(sessionLock) { if(v7==null||v7.IsClosed||v7.IsInvalid) OpenNoLock(); return Vocaloid7Native.RenderScore(v7!,score,PathManager.Inst.DependencyPath); }
    }
    private void CloseNoLock()
    {
        v6?.Dispose(); v7?.Dispose(); v6=null; v7=null; loaded=false;
    }
    public override void FreeMemory() { lock(sessionLock) CloseNoLock(); }
    public void Dispose() => FreeMemory();
}

internal static class VocaloidSingerLoader
{
    private sealed record V7Manifest(string BankName,string Version,IReadOnlyList<string> VoiceTypes);
    public static IEnumerable<USinger> FindAllSingers()
    {
        if(!OperatingSystem.IsIOS()) return Array.Empty<USinger>();
        var found=new List<USinger>();
        foreach(string root in PathManager.Inst.SingersPaths)
        {
            if(!Directory.Exists(root)) continue;
            try { found.AddRange(ScanV6(root)); }
            catch (Exception exception) { Log.Warning(exception,"Failed to scan VOCALOID6 voicebanks under {Root}",root); }
            try { found.AddRange(ScanV7(root)); }
            catch (Exception exception) { Log.Warning(exception,"Failed to scan VOCALOID7 voicebanks under {Root}",root); }
        }
        return found;
    }
    private static IEnumerable<USinger> ScanV6(string root)
    {
        string generatedPackages=MaterializeRawV6Packages(root);
        foreach(string scanRoot in new[]{root,generatedPackages}.Distinct(StringComparer.Ordinal))
        {
            if(!Directory.Exists(scanRoot)) continue;
            using JsonDocument doc=JsonDocument.Parse(Vocaloid6Native.ScanVoices(scanRoot));
            if(!doc.RootElement.TryGetProperty("voices",out JsonElement voices)||voices.ValueKind!=JsonValueKind.Array) continue;
            foreach(JsonElement voice in voices.EnumerateArray())
            {
                string path=GetString(voice,"voicePath");
                if(string.IsNullOrWhiteSpace(path)||!Directory.Exists(path)) continue;
                string name=GetString(voice,"name");
                if(string.IsNullOrWhiteSpace(name)) name=Path.GetFileName(path);
                yield return new VocaloidSinger($"vocaloid6/{Relative(scanRoot,path)}",name,path,USingerType.Vocaloid6,"","6",ReadV6Language(path));
            }
        }
    }

    // Raw VOCALOID6 Model folders are converted to tiny metadata-only packages.
    // Model weights remain in the user's original folder and are never copied.
    private static string MaterializeRawV6Packages(string root)
    {
        string packageRoot=Path.Combine(PathManager.Inst.CachePath,"Vocaloid6Packages");
        Directory.CreateDirectory(packageRoot);
        foreach(string directory in EnumerateDirectories(root))
        {
            if(File.Exists(Path.Combine(directory,"v6.yaml"))||File.Exists(Path.Combine(directory,"bank.json"))) continue;
            try { if(Directory.GetFiles(directory).Any(path=>Path.GetExtension(path).Equals(".vmanifest",StringComparison.OrdinalIgnoreCase))) continue; }
            catch { continue; }
            string[] timbreFiles;
            try { timbreFiles=Directory.GetFiles(directory).Where(path=>Path.GetExtension(path).Equals(".vtb2",StringComparison.OrdinalIgnoreCase)).ToArray(); }
            catch { continue; }
            foreach(string timbrePath in timbreFiles)
            {
                string stem=Path.GetFileNameWithoutExtension(timbrePath);
                string pitchPath=Path.Combine(directory,stem+".vpit");
                if(!File.Exists(pitchPath)) pitchPath=Path.Combine(directory,"VOCALOID6.vpit");
                string timingPath=Path.Combine(directory,stem+".vtmg");
                if(!File.Exists(timingPath)) timingPath=Path.Combine(directory,"VOCALOID6.vtmg");
                if(!File.Exists(pitchPath)||!File.Exists(timingPath)) continue;

                string identity=Path.GetFullPath(timbrePath)+"|"+stem;
                string hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..20];
                string bankId="RAW_"+hash;
                string package=Path.Combine(packageRoot,hash);
                Directory.CreateDirectory(package);
                string modelDirectory=Path.GetFullPath(directory);
                if(modelDirectory.Contains('"')||modelDirectory.Contains('\n')||modelDirectory.Contains('\r')) continue;
                File.WriteAllText(Path.Combine(package,"v6.yaml"),
                    $"format_version: 1\nbank_id: {bankId}\nlanguage_id: 0\nmodel_directory: \"{modelDirectory}\"\n",
                    new UTF8Encoding(false));
                var component=new Dictionary<string,object>{
                    [$"Components\\{bankId}"]=new{
                        PModelName=Path.GetFileNameWithoutExtension(pitchPath),
                        TModelName=stem,
                        NPIdx=0,
                        Languages=19
                    }
                };
                File.WriteAllText(Path.Combine(package,"bank.json"),JsonSerializer.Serialize(component),new UTF8Encoding(false));
                string display=Path.GetFileName(directory);
                if(timbreFiles.Length>1) display+=$" ({stem})";
                File.WriteAllText(Path.Combine(package,"character.txt"),$"Name={display}\n",new UTF8Encoding(false));
            }
        }
        return packageRoot;
    }

    private static IEnumerable<string> EnumerateDirectories(string root)
    {
        var pending=new Stack<(string path,int depth)>(); pending.Push((root,0)); int visited=0;
        while(pending.Count>0&&visited++<10000)
        {
            var (directory,depth)=pending.Pop();
            if(depth>8) continue;
            yield return directory;
            if(depth==8) continue;
            string[] children;
            try { children=Directory.GetDirectories(directory); } catch { continue; }
            foreach(string child in children)
                try { if((File.GetAttributes(child)&FileAttributes.ReparsePoint)==0) pending.Push((child,depth+1)); } catch { }
        }
    }

    private static IEnumerable<USinger> ScanV7(string root)
    {
        foreach(string file in EnumerateManifests(root))
        {
            V7Manifest manifest;
            try { manifest=ReadManifest(file); } catch { continue; }
            string dir=Path.GetDirectoryName(file)!;
            string relative=Relative(root,dir);
            foreach(string voiceType in manifest.VoiceTypes)
            {
                string name=string.IsNullOrWhiteSpace(manifest.BankName)?Path.GetFileName(dir):manifest.BankName;
                if(manifest.VoiceTypes.Count>1) name += " ("+voiceType+")";
                yield return new VocaloidSinger($"vocaloid7/{relative}#{voiceType}",name,dir,USingerType.Vocaloid7,voiceType,manifest.Version,0);
            }
        }
    }
    private static IEnumerable<string> EnumerateManifests(string root)
    {
        var pending=new Stack<(string path,int depth)>(); pending.Push((root,0)); int visited=0;
        while(pending.Count>0&&visited++<10000)
        {
            var (dir,depth)=pending.Pop(); if(depth>8) continue;
            string[] files; try { files=Directory.GetFiles(dir).Where(path=>Path.GetExtension(path).Equals(".vmanifest",StringComparison.OrdinalIgnoreCase)).ToArray(); } catch { files=Array.Empty<string>(); }
            foreach(string file in files) yield return file;
            if(depth==8) continue;
            string[] children; try { children=Directory.GetDirectories(dir); } catch { continue; }
            foreach(string child in children) try { if((File.GetAttributes(child)&FileAttributes.ReparsePoint)==0) pending.Push((child,depth+1)); } catch { }
        }
    }
    private static V7Manifest ReadManifest(string path)
    {
        string bank="",version=""; var types=new List<string>(); bool inType=false;
        using var reader=new StreamReader(path,detectEncodingFromByteOrderMarks:true);
        string? line;
        while((line=reader.ReadLine())!=null)
        {
            line=line.Trim(); if(line=="[[/VoiceBank]]") break;
            if(line=="[[VoiceType]]"){inType=true;continue;}
            if(line=="[[/VoiceType]]"){inType=false;continue;}
            int eq=line.IndexOf('='); if(eq<0) continue;
            string key=line[..eq].Trim(), value=line[(eq+1)..].Trim().Trim('"');
            if(inType&&key=="VoiceTypeName"&&!string.IsNullOrWhiteSpace(value)) types.Add(value);
            else if(!inType&&key=="BankName") bank=value;
            else if(!inType&&key=="Version") version=value;
        }
        if(types.Count==0) throw new InvalidDataException("No VOCALOID7 voice types found.");
        return new V7Manifest(bank,version,types.Distinct(StringComparer.Ordinal).ToArray());
    }
    private static int ReadV6Language(string dir)
    {
        try { foreach(string line in File.ReadLines(Path.Combine(dir,"v6.yaml"))) { var p=line.Split(':',2); if(p.Length==2&&p[0].Trim()=="language_id"&&int.TryParse(p[1].Trim(),out int id)&&id is 0 or 1 or 4)return id; } } catch { }
        return 0;
    }
    private static string GetString(JsonElement e,string p)=>e.TryGetProperty(p,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"": "";
    private static string Relative(string root,string path)=>Path.GetRelativePath(root,path).Replace(Path.DirectorySeparatorChar,'/').Replace(Path.AltDirectorySeparatorChar,'/');
}
