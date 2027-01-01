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
    private readonly int[] supportedLanguages;
    private readonly object sessionLock = new();
    private Vocaloid6Native.VoiceHandle? v6;
    private Vocaloid7Native.VoiceHandle? v7;
    private int v7LanguageId;

    internal VocaloidSinger(string id, string name, string location, USingerType singerType,
        string voiceType, string version, int languageId, int[]? supportedLanguages=null)
    {
        this.id=id; this.name=name; this.location=location; this.singerType=singerType;
        this.voiceType=voiceType; this.version=version; this.languageId=languageId;
        this.supportedLanguages=supportedLanguages??new[]{languageId};
        found=true;
    }

    public override string Id => id;
    public override string Name => name;
    public override USingerType SingerType => singerType;
    public override string BasePath => location;
    public override string Location => location;
    public override string Voice => voiceType;
    public override string Version => version;
    public override string OtherInfo
    {
        get
        {
            string generation = singerType == USingerType.Vocaloid6 ? "VOCALOID 6" : "VOCALOID 7";
            string languages = string.Join(", ", supportedLanguages.Distinct().Select(LanguageName));
            string styles = string.IsNullOrWhiteSpace(voiceType) ? string.Empty : $" · {voiceType}";
            string versionInfo = string.IsNullOrWhiteSpace(version) ? string.Empty : $" · {version}";
            return $"{generation}{versionInfo}{styles} · {languages}";
        }
    }
    public override IList<string> Errors => Directory.Exists(location)
        ? Array.Empty<string>()
        : new[] { "The voicebank folder is missing. Reinstall or relink this voicebank." };
    public override IList<USubbank> Subbanks => Array.Empty<USubbank>();
    internal int NativeLanguageId => languageId;
    internal bool SupportsLanguage(int id)=>supportedLanguages.Contains(id);

    private static string LanguageName(int id) => id switch
    {
        0 => "Japanese",
        1 => "English",
        4 => "Mandarin",
        _ => $"Language {id}"
    };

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
        else
        {
            v7=Vocaloid7Native.OpenVoice(location, string.IsNullOrWhiteSpace(voiceType)?null:voiceType, -1, languageId);
            v7LanguageId=languageId;
        }
        loaded=true;
    }
    internal Vocaloid6RenderResult RenderV6(string score)
    {
        lock(sessionLock) { if(v6==null||v6.IsClosed||v6.IsInvalid) OpenNoLock(); return Vocaloid6Native.RenderScore(v6!,score); }
    }
    internal Vocaloid7RenderResult RenderV7(string score,int nativeLanguage)
    {
        lock(sessionLock)
        {
            if(!Loaded) OpenNoLock();
            if(v7==null||v7.IsClosed||v7.IsInvalid||v7LanguageId!=nativeLanguage)
            {
                v7?.Dispose();
                v7=Vocaloid7Native.OpenVoice(location,string.IsNullOrWhiteSpace(voiceType)?null:voiceType,-1,nativeLanguage);
                v7LanguageId=nativeLanguage;
            }
            return Vocaloid7Native.RenderScore(v7!,score,PathManager.Inst.DependencyPath);
        }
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
        string dropInRoot=PathManager.Inst.VocaloidVoicebanksPath;
        try { Directory.CreateDirectory(dropInRoot); }
        catch(Exception exception) { Log.Warning(exception,"Could not create the VOCALOID voicebank drop-in folder at {Root}",dropInRoot); }
        string[] scanRoots=PathManager.Inst.SingersPaths
            .Append(dropInRoot)
            .Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal)
            .ToArray();
        foreach(string root in scanRoots)
        {
            if(!Directory.Exists(root)) continue;
            try { found.AddRange(ScanV6(root)); }
            catch (Exception exception) { Log.Warning(exception,"Failed to scan VOCALOID6 voicebanks under {Root}",root); }
            try { found.AddRange(ScanV7(root)); }
            catch (Exception exception) { Log.Warning(exception,"Failed to scan VOCALOID7 voicebanks under {Root}",root); }
        }
        string generatedPackages=Path.Combine(PathManager.Inst.CachePath,"Vocaloid6Packages");
        try { found.AddRange(ScanV6Packages(generatedPackages)); }
        catch (Exception exception) { Log.Warning(exception,"Failed to scan generated VOCALOID6 packages under {Root}",generatedPackages); }
        return found;
    }
    private static IEnumerable<USinger> ScanV6(string root)
    {
        MaterializeRawV6Packages(root);
        return ScanV6Packages(root);
    }

    private static IEnumerable<USinger> ScanV6Packages(string scanRoot)
    {
        if(!Directory.Exists(scanRoot)) yield break;
        using JsonDocument doc=JsonDocument.Parse(Vocaloid6Native.ScanVoices(scanRoot));
        if(!doc.RootElement.TryGetProperty("voices",out JsonElement voices)||voices.ValueKind!=JsonValueKind.Array) yield break;
        foreach(JsonElement voice in voices.EnumerateArray())
        {
            string path=GetString(voice,"voicePath");
            if(string.IsNullOrWhiteSpace(path)||!Directory.Exists(path)) continue;
            string name=GetString(voice,"name");
            if(string.IsNullOrWhiteSpace(name)) name=Path.GetFileName(path);
            int language=ReadV6Language(path);
            yield return new VocaloidSinger($"vocaloid6/{Relative(scanRoot,path)}",name,path,USingerType.Vocaloid6,"","6",language,ReadV6Languages(path,language));
        }
    }

    // Raw VOCALOID6 model folders become small cache packages; model files are
    // symlinked where possible and copied only when the filesystem requires it.
    private static string MaterializeRawV6Packages(string root)
    {
        string packageRoot=Path.Combine(PathManager.Inst.CachePath,"Vocaloid6Packages");
        Directory.CreateDirectory(packageRoot);
        foreach(string directory in EnumerateDirectories(root))
        {
            if(HasNativeBankAncestor(directory,root)) continue;

            string[] timbreFiles;
            try { timbreFiles=Directory.GetFiles(directory).Where(path=>Path.GetExtension(path).Equals(".vtb2",StringComparison.OrdinalIgnoreCase)).ToArray(); }
            catch { continue; }
            string folderName=Path.GetFileName(directory);
            string characterName=ReadRawV6CharacterName(directory,folderName);
            foreach(string timbrePath in timbreFiles)
            {
                string stem=Path.GetFileNameWithoutExtension(timbrePath);
                string? pitchPath=FindRawModelFile(directory,root,stem+".vpit");
                string pitchModel=stem;
                if(pitchPath==null)
                {
                    pitchPath=FindRawModelFile(directory,root,"VOCALOID6.vpit");
                    pitchModel="VOCALOID6";
                }
                string? timingPath=FindRawModelFile(directory,root,stem+".vtmg");
                if(timingPath==null) timingPath=FindRawModelFile(directory,root,"VOCALOID6.vtmg");
                if(pitchPath==null||timingPath==null)
                {
                    Log.Warning("Skipping raw VOCALOID6 model {Model}: matching/shared pitch or timing model is missing",timbrePath);
                    continue;
                }

                string identity=Path.GetFullPath(timbrePath)+"|"+stem;
                string hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..20];
                string bankId="RAW_"+hash;
                string package=Path.Combine(packageRoot,hash);
                string modelDirectory=Path.Combine(package,"Models");
                string modelTimbre=Path.Combine(modelDirectory,stem+".vtb2");
                string modelPitch=Path.Combine(modelDirectory,pitchModel+".vpit");
                string modelTiming=Path.Combine(modelDirectory,stem+".vtmg");
                string stampPath=Path.Combine(package,"raw-models.stamp");
                var modelFiles=new[]{timbrePath,pitchPath,timingPath};
                var stampFiles=modelFiles.Concat(new[]{"character.txt","character.yaml","icon.png","standing.png","banner.png","portrait.png","logo.png"}
                    .Select(name=>Path.Combine(directory,name)).Where(File.Exists));
                string stamp=string.Join("\n",stampFiles.Select(path=>
                {
                    var info=new FileInfo(path);
                    return $"{Path.GetFullPath(path)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
                }));
                bool reusable=false;
                try
                {
                    reusable=File.ReadAllText(stampPath)==stamp
                        &&File.Exists(modelTimbre)&&File.Exists(modelPitch)&&File.Exists(modelTiming)
                        &&File.Exists(Path.Combine(package,"v6.yaml"))&&File.Exists(Path.Combine(package,"bank.json"));
                }
                catch { }
                if(reusable) continue;

                Directory.CreateDirectory(package);
                foreach(string metadata in new[]{"character.yaml","icon.png","standing.png","banner.png","portrait.png","logo.png"})
                    try { File.Delete(Path.Combine(package,metadata)); } catch { }
                if(Directory.Exists(modelDirectory)) Directory.Delete(modelDirectory,true);
                Directory.CreateDirectory(modelDirectory);
                LinkOrCopyModel(timbrePath,modelTimbre);
                LinkOrCopyModel(pitchPath,modelPitch);
                LinkOrCopyModel(timingPath,modelTiming);

                string config=$"format_version: 1\nbank_id: {bankId}\nlanguage_id: 0\nmodel_directory: \"{modelDirectory}\"\n";
                File.WriteAllText(Path.Combine(package,"v6.yaml"),config,new UTF8Encoding(false));
                var component=new Dictionary<string,object>{
                    [$"Components\\{bankId}"]=new{
                        PModelName=pitchModel,
                        TModelName=stem,
                        NPIdx=0,
                        Languages=19
                    }
                };
                File.WriteAllText(Path.Combine(package,"bank.json"),JsonSerializer.Serialize(component),new UTF8Encoding(false));
                string display=characterName;
                if(timbreFiles.Length>1) display+=$" ({stem})";
                File.WriteAllText(Path.Combine(package,"character.txt"),$"Name={display}\n",new UTF8Encoding(false));
                CopyRawV6Metadata(directory,package);
                File.WriteAllText(stampPath,stamp,new UTF8Encoding(false));
            }
        }
        return packageRoot;
    }

    private static bool HasNativeBankAncestor(string directory,string root)
    {
        string rootFull=Path.GetFullPath(root);
        DirectoryInfo? current=new DirectoryInfo(directory);
        while(current!=null)
        {
            if(File.Exists(Path.Combine(current.FullName,"v6.yaml"))
                ||File.Exists(Path.Combine(current.FullName,"bank.json"))) return true;
            try
            {
                if(Directory.GetFiles(current.FullName).Any(path=>Path.GetExtension(path).Equals(".vmanifest",StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            catch { }
            if(Path.GetFullPath(current.FullName)==rootFull) break;
            current=current.Parent;
        }
        return false;
    }

    private static string? FindRawModelFile(string directory,string root,string fileName)
    {
        string rootFull=Path.GetFullPath(root);
        DirectoryInfo? current=new DirectoryInfo(Path.GetFullPath(directory));
        for(int depth=0;current!=null&&depth<9;depth++,current=current.Parent)
        {
            string relative=Path.GetRelativePath(rootFull,current.FullName);
            if(relative==".."||relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)
                ||Path.IsPathRooted(relative)) break;
            string candidate=Path.Combine(current.FullName,fileName);
            if(File.Exists(candidate)) return candidate;
            if(string.Equals(current.FullName,rootFull,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)) break;
        }
        return null;
    }

    private static void LinkOrCopyModel(string source,string destination)
    {
        try { File.Delete(destination); } catch { }
        try { File.CreateSymbolicLink(destination,Path.GetFullPath(source)); }
        catch { File.Copy(source,destination,overwrite:true); }
    }

    private static string ReadRawV6CharacterName(string directory,string fallback)
    {
        try
        {
            string character=Path.Combine(directory,"character.txt");
            if(File.Exists(character))
                foreach(string line in File.ReadLines(character))
                    if(line.TrimStart().StartsWith("Name=",StringComparison.OrdinalIgnoreCase))
                        return line[(line.IndexOf('=')+1)..].Trim();
        }
        catch { }
        try
        {
            string yaml=Path.Combine(directory,"character.yaml");
            if(File.Exists(yaml))
                foreach(string line in File.ReadLines(yaml))
                {
                    string trimmed=line.Trim();
                    if(trimmed.StartsWith("name:",StringComparison.OrdinalIgnoreCase))
                        return trimmed[5..].Trim().Trim('"','\'');
                }
        }
        catch { }
        return fallback;
    }

    private static void CopyRawV6Metadata(string source,string destination)
    {
        foreach(string fileName in new[]{"character.yaml","icon.png","standing.png","banner.png","portrait.png","logo.png"})
        {
            string sourcePath=Path.Combine(source,fileName);
            if(!File.Exists(sourcePath)) continue;
            try { File.Copy(sourcePath,Path.Combine(destination,fileName),overwrite:true); } catch { }
        }
    }

    private static IEnumerable<string> EnumerateDirectories(string root)
    {
        var pending=new Stack<(string path,int depth)>(); pending.Push((root,0)); int visited=0;
        while(pending.Count>0)
        {
            if(visited++>=10000)
            {
                Log.Warning("VOCALOID6 discovery stopped after 10000 directories under {Root}; some voicebanks may not have been scanned",root);
                yield break;
            }
            var (directory,depth)=pending.Pop();
            yield return directory;
            string[] children;
            try { children=Directory.GetDirectories(directory); }
            catch(Exception exception)
            {
                Log.Warning(exception,"Could not inspect VOCALOID6 discovery directory {Directory}",directory);
                continue;
            }
            if(depth>=8)
            {
                if(children.Length>0)
                    Log.Warning("VOCALOID6 discovery reached its maximum depth of 8 at {Directory}; nested voicebanks may not have been scanned",directory);
                continue;
            }
            foreach(string child in children)
                try { if((File.GetAttributes(child)&FileAttributes.ReparsePoint)==0) pending.Push((child,depth+1)); } catch(Exception exception) { Log.Debug(exception,"Could not inspect VOCALOID6 directory entry {Directory}",child); }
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
                yield return new VocaloidSinger($"vocaloid7/{relative}#{voiceType}",name,dir,USingerType.Vocaloid7,voiceType,manifest.Version,0,new[]{0,1,4});
            }
        }
    }
    private static IEnumerable<string> EnumerateManifests(string root)
    {
        var pending=new Stack<(string path,int depth)>(); pending.Push((root,0)); int visited=0;
        while(pending.Count>0)
        {
            if(visited++>=10000)
            {
                Log.Warning("VOCALOID7 discovery stopped after 10000 directories under {Root}; some manifests may not have been scanned",root);
                yield break;
            }
            var (dir,depth)=pending.Pop();
            string[] files;
            try { files=Directory.GetFiles(dir).Where(path=>Path.GetExtension(path).Equals(".vmanifest",StringComparison.OrdinalIgnoreCase)).ToArray(); }
            catch(Exception exception)
            {
                Log.Warning(exception,"Could not inspect VOCALOID7 manifest directory {Directory}",dir);
                files=Array.Empty<string>();
            }
            foreach(string file in files) yield return file;
            string[] children;
            try { children=Directory.GetDirectories(dir); }
            catch(Exception exception)
            {
                Log.Warning(exception,"Could not inspect VOCALOID7 directory {Directory}",dir);
                continue;
            }
            if(depth>=8)
            {
                if(children.Length>0)
                    Log.Warning("VOCALOID7 discovery reached its maximum depth of 8 at {Directory}; nested manifests may not have been scanned",dir);
                continue;
            }
            foreach(string child in children)
                try { if((File.GetAttributes(child)&FileAttributes.ReparsePoint)==0) pending.Push((child,depth+1)); }
                catch(Exception exception) { Log.Debug(exception,"Could not inspect VOCALOID7 directory entry {Directory}",child); }
        }
    }
    private static V7Manifest ReadManifest(string path)
    {
        string directory=Path.GetDirectoryName(path)
            ??throw new InvalidDataException("The VOCALOID7 manifest has no parent directory.");
        using JsonDocument document=JsonDocument.Parse(Vocaloid7Native.ReadManifest(directory));
        JsonElement root=document.RootElement;
        string bank=GetString(root,"bankName");
        string version=GetString(root,"version");
        var types=new List<string>();
        if(root.TryGetProperty("voiceTypes",out JsonElement voiceTypes)
            &&voiceTypes.ValueKind==JsonValueKind.Array)
        {
            foreach(JsonElement item in voiceTypes.EnumerateArray())
                if(item.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(item.GetString()))
                    types.Add(item.GetString()!);
        }
        if(types.Count==0) throw new InvalidDataException("No VOCALOID7 voice types found.");
        return new V7Manifest(bank,version,types.Distinct(StringComparer.Ordinal).ToArray());
    }
    private static int ReadV6Language(string dir)
    {
        try { foreach(string line in File.ReadLines(Path.Combine(dir,"v6.yaml"))) { var p=line.Split(':',2); if(p.Length==2&&p[0].Trim()=="language_id"&&int.TryParse(p[1].Trim(),out int id)&&id is 0 or 1 or 4)return id; } } catch { }
        return 0;
    }
    private static int[] ReadV6Languages(string directory,int fallback)
    {
        try
        {
            string bankId=string.Empty;
            foreach(string line in File.ReadLines(Path.Combine(directory,"v6.yaml")))
            {
                string[] parts=line.Split(':',2);
                if(parts.Length==2&&parts[0].Trim()=="bank_id") bankId=parts[1].Trim().Trim('"', '\'');
            }
            using JsonDocument bank=JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,"bank.json")));
            if(string.IsNullOrWhiteSpace(bankId)
                ||!bank.RootElement.TryGetProperty($"Components\\{bankId}",out JsonElement component)) return new[]{fallback};
            int mask=component.TryGetProperty("Languages",out JsonElement languages)
                &&languages.ValueKind==JsonValueKind.Number?languages.GetInt32():19;
            int[] supported=new[]{0,1,4}.Where(id=>(mask&(1<<id))!=0).ToArray();
            return supported.Length==0?new[]{fallback}:supported;
        }
        catch { return new[]{fallback}; }
    }

    private static string GetString(JsonElement e,string p)=>e.TryGetProperty(p,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"": "";
    private static string Relative(string root,string path)=>Path.GetRelativePath(root,path).Replace(Path.DirectorySeparatorChar,'/').Replace(Path.AltDirectorySeparatorChar,'/');
}
