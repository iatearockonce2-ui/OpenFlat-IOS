using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render.VocaloidNative;

public abstract class VocaloidRendererBase : IRenderer
{
    private const int SampleRate=44100;
    private const double PrerollMs=500;
    private static readonly ConcurrentDictionary<ulong,RenderPitchResult> pitchCache=new();
    public abstract USingerType SingerType {get;}
    protected abstract string RendererName {get;}
    protected abstract bool IsV6 {get;}
    public bool SupportsRenderPitch=>true;
    public bool SupportsPhonemeEnvelope=>false;
    public bool SupportsExpression(UExpressionDescriptor descriptor)=>false;
    public RenderResult Layout(RenderPhrase phrase)=>new(){positionMs=phrase.positionMs,leadingMs=PrerollMs,estimatedLengthMs=Math.Max(0,phrase.durationMs+2000)};
    public async Task<RenderResult> Render(RenderPhrase phrase,Progress progress,int trackNo,CancellationTokenSource cancellation,bool isPreRender=false,RenderPhraseEvents? renderEvents=null)
    {
        if(phrase.singer is not VocaloidSinger singer) throw new InvalidOperationException($"{RendererName} requires a native VOCALOID singer.");
        var result=Layout(phrase);
        string score=BuildScore(phrase,singer);
        progress.Complete(0,$"Track {trackNo+1}: {RendererName}");
        if(cancellation.IsCancellationRequested)return result;
        object rendered=await Task.Run<object>(()=>{cancellation.Token.ThrowIfCancellationRequested();return IsV6?(object)singer.RenderV6(score):singer.RenderV7(score);},cancellation.Token).ConfigureAwait(false);
        if(cancellation.IsCancellationRequested)return result;
        if(rendered is Vocaloid6RenderResult a){result.samples=a.Samples;pitchCache[phrase.hash]=MakePitch(phrase,a.Pitches,a.PitchFrameMs);}
        else if(rendered is Vocaloid7RenderResult b){result.samples=b.Samples;pitchCache[phrase.hash]=MakePitch(phrase,b.Pitches,b.PitchFrameMs);}
        result.estimatedLengthMs=result.samples.Length*1000.0/SampleRate;
        progress.Complete(phrase.phones.Length,$"Track {trackNo+1}: {RendererName}");
        Renderers.ApplyDynamics(phrase,result);
        DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
        return result;
    }
    private static string BuildScore(RenderPhrase phrase,VocaloidSinger singer)
    {
        double tempo=phrase.phones.FirstOrDefault()?.tempo??120.0;
        var notes=phrase.notes.Select((note,index)=>new{
            startTick=(long)note.position,durationTick=(long)Math.Max(1,note.duration),
            pitch=note.tone,lyric=note.lyric,
            phonemes=string.Empty,
            languageId=LanguageId(phrase.phonemizerLanguage,singer.NativeLanguageId)
        }).ToArray();
        return JsonSerializer.Serialize(new{tempoBpm=tempo>0?tempo:120.0,languageId=LanguageId(phrase.phonemizerLanguage,singer.NativeLanguageId),notes});
    }
    private static int LanguageId(string? language,int fallback)
    {
        if(string.IsNullOrWhiteSpace(language)) return fallback;
        string value=language.Trim().ToLowerInvariant();
        if(value.Contains("english")||value=="en") return 1;
        if(value.Contains("chinese")||value.Contains("mandarin")||value=="zh"||value=="zh-cn") return 4;
        if(value.Contains("japanese")||value=="ja"||value=="jp") return 0;
        return fallback;
    }
    private static RenderPitchResult MakePitch(RenderPhrase phrase,float[] pitches,double frameMs)
    {
        if(frameMs<=0)frameMs=5;
        var ticks=new float[pitches.Length];
        for(int i=0;i<pitches.Length;i++) ticks[i]=phrase.timeAxis.MsPosToTickPos(phrase.positionMs-PrerollMs+i*frameMs)-phrase.position;
        return new RenderPitchResult{ticks=ticks,tones=pitches,voiced=pitches.Select(p=>p>=0).ToArray()};
    }
    public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase)=>pitchCache.TryGetValue(phrase.hash,out var p)?p:null;
    public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer,URenderSettings renderSettings)=>Array.Empty<UExpressionDescriptor>();
}
[Renderer(Renderers.VOCALOID6,USingerType.Vocaloid6)]
public sealed class Vocaloid6Renderer:VocaloidRendererBase
{
    public override USingerType SingerType=>USingerType.Vocaloid6;
    protected override string RendererName=>Renderers.VOCALOID6;
    protected override bool IsV6=>true;
    public Vocaloid6Renderer(){}
}
[Renderer(Renderers.VOCALOID7,USingerType.Vocaloid7)]
public sealed class Vocaloid7Renderer:VocaloidRendererBase
{
    public override USingerType SingerType=>USingerType.Vocaloid7;
    protected override string RendererName=>Renderers.VOCALOID7;
    protected override bool IsV6=>false;
    public Vocaloid7Renderer(){}
}
