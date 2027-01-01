using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    private const double EngineTempoBpm=120;
    private const double EngineTicksPerMs=EngineTempoBpm*480.0/60000.0;
    private static readonly ConcurrentDictionary<(USingerType SingerType,ulong Hash),RenderPitchResult> pitchCache=new();
    private static readonly ConcurrentQueue<((USingerType SingerType,ulong Hash) Key,RenderPitchResult Value)> pitchCacheOrder=new();
    private const int PitchCacheLimit=128;

    private sealed record ScoreNote(int Index,double StartMs,double EndMs,int Pitch,string Lyric,string Phonemes,int[] PhonemeTicks);
    private sealed record ScoreBatch(double AnchorMs,double EndMs,string[] Scores);

    public abstract USingerType SingerType {get;}
    protected abstract string RendererName {get;}
    protected abstract bool IsV6 {get;}
    public bool SupportsRenderPitch=>true;
    public bool SupportsPhonemeEnvelope=>false;
    // OpenFlat's DYN curve is sampled into RenderPhrase.dynamics and applied
    // after native synthesis. This is an actual supported host-side expression,
    // not a decorative native control; other expressions stay hidden until their
    // native parameter semantics and ranges are mapped.
    public bool SupportsExpression(UExpressionDescriptor descriptor)
        =>descriptor.abbr==Format.Ustx.DYN;
    public (double HeadMs,double TailMs) PhrasePadding(USinger singer,IEnumerable<UPhoneme> phonemes)=>(PrerollMs,1500);

    public RenderResult Layout(RenderPhrase phrase)
    {
        ScoreBatch batch=CreateScores(phrase,phrase.singer as VocaloidSinger,IsV6);
        if(batch.Scores.Length==0)
        {
            return new RenderResult
            {
                positionMs=phrase.positionMs,
                leadingMs=0,
                samples=Array.Empty<float>(),
                estimatedLengthMs=0
            };
        }
        return new RenderResult
        {
            positionMs=batch.AnchorMs,
            leadingMs=PrerollMs,
            samples=Array.Empty<float>(),
            estimatedLengthMs=Math.Max(0,batch.EndMs-batch.AnchorMs+2000)
        };
    }

    public async Task<RenderResult> Render(RenderPhrase phrase,Progress progress,int trackNo,
        CancellationTokenSource cancellation,bool isPreRender=false,RenderPhraseEvents? renderEvents=null)
    {
        if(phrase.singer is not VocaloidSinger singer||singer.SingerType!=SingerType)
            throw new InvalidOperationException($"{RendererName} requires a matching native VOCALOID singer.");
        ScoreBatch batch=CreateScores(phrase,singer,IsV6);
        var result=new RenderResult
        {
            positionMs=batch.Scores.Length==0?phrase.positionMs:batch.AnchorMs,
            leadingMs=batch.Scores.Length==0?0:PrerollMs,
            samples=Array.Empty<float>(),
            estimatedLengthMs=batch.Scores.Length==0?0:Math.Max(0,batch.EndMs-batch.AnchorMs+2000)
        };
        if(batch.Scores.Length==0)
        {
            progress.Complete(phrase.phones.Length,$"Track {trackNo+1}: {RendererName}");
            return result;
        }
        progress.Complete(0,$"Track {trackNo+1}: {RendererName}");
        if(cancellation.IsCancellationRequested)return result;

        var rendered=await Task.Run(() =>
        {
            var voices=new List<(float[] Samples,float[] Pitches,double PitchFrameMs)>();
            foreach(string score in batch.Scores)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if(IsV6)
                {
                    var voice=singer.RenderV6(score);
                    voices.Add((voice.Samples,voice.Pitches,voice.PitchFrameMs));
                }
                else
                {
                    var voice=singer.RenderV7(score,LanguageId(phrase.phonemizerLanguage,singer));
                    voices.Add((voice.Samples,voice.Pitches,voice.PitchFrameMs));
                }
            }
            return voices;
        },cancellation.Token).ConfigureAwait(false);

        if(cancellation.IsCancellationRequested)return result;
        int sampleCount=rendered.Count==0?0:rendered.Max(item=>item.Samples.Length);
        result.samples=new float[sampleCount];
        foreach(var voice in rendered)
            for(int i=0;i<voice.Samples.Length;i++)
                if(float.IsFinite(voice.Samples[i]))
                    result.samples[i]+=voice.Samples[i];

        // Sum polyphonic lanes without hard clipping. If their combined peak
        // exceeds full scale, apply one phrase-wide gain so the waveform shape
        // and relative dynamics are preserved.
        float peak=0;
        for(int i=0;i<result.samples.Length;i++)
            peak=Math.Max(peak,Math.Abs(result.samples[i]));
        if(peak>1f)
        {
            float gain=1f/peak;
            for(int i=0;i<result.samples.Length;i++)
                result.samples[i]*=gain;
        }

        if(rendered.Count>0)
        {
            var melody=rendered[0];
            StorePitch((SingerType,phrase.hash),MakePitch(phrase,batch.AnchorMs,melody.Pitches,melody.PitchFrameMs));
        }
        result.estimatedLengthMs=result.samples.Length*1000.0/SampleRate;
        progress.Complete(phrase.phones.Length,$"Track {trackNo+1}: {RendererName}");
        Renderers.ApplyDynamics(phrase,result);
        DocManager.Inst.ExecuteCmd(new WaveformReadyNotification());
        return result;
    }

    private static ScoreBatch CreateScores(RenderPhrase phrase,VocaloidSinger? singer,bool isV6)
    {
        // Keep the original phrase note index. RenderPhrase.phones references
        // noteIndex in the unfiltered phrase.notes array; filtering first and
        // assigning new indices silently attached phonemes to the wrong notes
        // whenever an earlier rest/invalid note was removed.
        var notes=phrase.notes
            .Select((note,index)=>new ScoreNote(
                index,
                phrase.timeAxis.TickPosToMsPos(phrase.position+note.position),
                phrase.timeAxis.TickPosToMsPos(phrase.position+note.position+note.duration),
                note.tone,note.lyric??string.Empty,
                string.Join(" ",phrase.phones
                    .Where(phone=>phone.noteIndex==index)
                    .OrderBy(phone=>phone.position)
                    .Select(phone=>phone.phoneme)
                    .Where(phoneme=>!string.IsNullOrWhiteSpace(phoneme))),
                BuildPhonemeTicks(phrase,note,index)))
            .Where(note=>note.EndMs>note.StartMs&&note.Index>=0&&note.Pitch>=0&&note.Pitch<=127)
            .OrderBy(note=>note.StartMs)
            .ThenBy(note=>note.EndMs)
            .ToArray();
        if(notes.Length==0)return new ScoreBatch(phrase.positionMs,phrase.endMs,Array.Empty<string>());

        // The native engines accept monophonic scores. Partition overlapping notes
        // into independent voices, then mix the resulting buffers at one shared origin.
        var lanes=new List<List<ScoreNote>>();
        var laneEnds=new List<double>();
        foreach(ScoreNote note in notes)
        {
            int lane=laneEnds.FindIndex(end=>end<=note.StartMs);
            if(lane<0){lane=lanes.Count;lanes.Add(new List<ScoreNote>());laneEnds.Add(double.NegativeInfinity);}
            lanes[lane].Add(note);
            laneEnds[lane]=note.EndMs;
        }

        double anchorMs=notes[0].StartMs;
        double endMs=notes.Max(note=>note.EndMs);
        int languageId=LanguageId(phrase.phonemizerLanguage,singer);
        float[]? pitchValues=null;
        long[]? pitchTicks=null;
        // The host pitch grid is a MIDI-cent contour at five-tick intervals.
        // The native score APIs accept the same contour as score-relative ticks.
        // A single contour cannot represent multiple simultaneous pitches, so
        // only attach it when this phrase maps to one monophonic native lane.
        if(lanes.Count==1)
            TryBuildPitchEdit(phrase,anchorMs,out pitchValues,out pitchTicks);

        var scores=new List<string>();
        foreach(List<ScoreNote> lane in lanes)
        {
            var nativeNotes=new List<object>();
            for(int i=0;i<lane.Count;i++)
            {
                ScoreNote note=lane[i];
                long start=(long)Math.Round((note.StartMs-anchorMs)*EngineTicksPerMs);
                long end=(long)Math.Round((note.EndMs-anchorMs)*EngineTicksPerMs);
                if(i+1<lane.Count)
                {
                    long nextStart=(long)Math.Round((lane[i+1].StartMs-anchorMs)*EngineTicksPerMs);
                    end=Math.Min(end,nextStart);
                }
                if(end<=start)continue;
                // The V6 bridge's NoteInput schema currently accepts only lyric,
                // phonemes and language fields; it silently ignores V7-only vibrato
                // and phoneme timing hints. Do not serialize controls the engine
                // cannot consume. V7 accepts both fields in its native ScoreNote.
                var nativeNote = new Dictionary<string, object>
                {
                    ["startTick"] = start,
                    ["durationTick"] = end - start,
                    ["pitch"] = note.Pitch,
                    ["lyric"] = note.Lyric,
                    ["phonemes"] = note.Phonemes,
                    ["languageId"] = languageId
                };
                if (!isV6)
                {
                    if (note.PhonemeTicks.Length > 0)
                        nativeNote["phonemeTicks"] = note.PhonemeTicks;
                    nativeNote["vibrato"] = new { ai = Preferences.Default.VocaloidAiTuningAssist };
                }
                nativeNotes.Add(nativeNote);
            }
            if(nativeNotes.Count>0)
            {
                var score=new Dictionary<string,object>
                {
                    ["tempoBpm"]=EngineTempoBpm,
                    ["languageId"]=languageId,
                    ["notes"]=nativeNotes
                };
                // The V6 bridge RenderRequest currently accepts only tempo, language and
                // notes. It ignores pitch and controller properties during JSON
                // deserialization, so only V7 receives these native score fields.
                if(!isV6&&lanes.Count==1&&pitchValues is {Length:>0}&&pitchTicks is {Length:>0})
                {
                    score["pitch"]=pitchValues;
                    score["pitchTicks"]=pitchTicks;
                }
                if(!isV6)
                {
                    object[] controllers=BuildNativeControllers(phrase,anchorMs);
                    if(controllers.Length>0)score["controllers"]=controllers;
                }
                scores.Add(JsonSerializer.Serialize(score));
            }
        }
        return new ScoreBatch(anchorMs,endMs,scores.ToArray());
    }

    // The native engines expose S5Air and S5Character controller curves.
    // OpenFlat BRE curve values already use the native signed -100..100 range.
    // GENC uses -100..100 while S5Character uses -64..63, so convert the
    // endpoints explicitly rather than passing a mismatched range.
    private static object[] BuildNativeControllers(RenderPhrase phrase,double anchorMs)
    {
        var controllers=new List<object>();
        object[] air=BuildControllerEvents(phrase,anchorMs,phrase.breathiness,
            value=>(int)Math.Clamp(Math.Round(value),-100,100));
        object[] character=BuildControllerEvents(phrase,anchorMs,phrase.gender,
            value=>(int)Math.Clamp(Math.Round(value*(value<0?64:63)/100.0),-64,63));
        if(air.Length>0)controllers.Add(new{name="S5Air",events=air});
        if(character.Length>0)controllers.Add(new{name="S5Character",events=character});
        return controllers.ToArray();
    }

    private static object[] BuildControllerEvents(RenderPhrase phrase,double anchorMs,
        float[] values,Func<float,int> convert)
    {
        if(values==null||values.Length==0)return Array.Empty<object>();
        var events=new List<object>();
        long previous=-1;
        for(int i=0;i<values.Length;i++)
        {
            if(!float.IsFinite(values[i]))continue;
            int absoluteTick=phrase.position-phrase.leading+i*5;
            double absoluteMs=phrase.timeAxis.TickPosToMsPos(absoluteTick);
            long tick=(long)Math.Round((absoluteMs-anchorMs)*EngineTicksPerMs);
            if(tick<0||tick>int.MaxValue-1440||tick<=previous)continue;
            events.Add(new{tick,value=convert(values[i])});
            previous=tick;
        }
        return events.ToArray();
    }

    // Both native VOCALOID score schemas accept per-phoneme onset hints. Preserve
    // OpenFlat's edited phoneme positions as offsets from each note, in the native
    // score tick grid. The native language converter expands model tokens while
    // retaining their source-token timing association.
    private static int[] BuildPhonemeTicks(RenderPhrase phrase,RenderNote note,int noteIndex)
    {
        double noteStartMs=phrase.timeAxis.TickPosToMsPos(phrase.position+note.position);
        var result=new List<int>();
        foreach(RenderPhone phone in phrase.phones
            .Where(phone=>phone.noteIndex==noteIndex)
            .OrderBy(phone=>phone.position))
        {
            if(string.IsNullOrWhiteSpace(phone.phoneme))continue;
            double phoneMs=phrase.timeAxis.TickPosToMsPos(phrase.position+phone.position);
            long offset=(long)Math.Round((phoneMs-noteStartMs)*EngineTicksPerMs);
            result.Add((int)Math.Clamp(offset,0,int.MaxValue-1440));
        }
        return result.ToArray();
    }

    private static void TryBuildPitchEdit(RenderPhrase phrase,double anchorMs,out float[]? values,out long[]? ticks)
    {
        var pitchValues=new List<float>();
        var pitchTicks=new List<long>();
        for(int i=0;i<phrase.pitches.Length;i++)
        {
            float value=phrase.pitches[i];
            if(!float.IsFinite(value))continue;
            int absoluteTick=phrase.position-phrase.leading+i*5;
            double absoluteMs=phrase.timeAxis.TickPosToMsPos(absoluteTick);
            long relativeTick=(long)Math.Round((absoluteMs-anchorMs)*EngineTicksPerMs);
            if(relativeTick<0||relativeTick>int.MaxValue-1440)continue;
            if(pitchTicks.Count>0&&relativeTick<pitchTicks[^1])continue;
            if(pitchTicks.Count>0&&relativeTick==pitchTicks[^1])
            {
                pitchValues[^1]=value;
                continue;
            }
            pitchValues.Add(value);
            pitchTicks.Add(relativeTick);
        }
        values=pitchValues.Count>0?pitchValues.ToArray():null;
        ticks=pitchTicks.Count>0?pitchTicks.ToArray():null;
    }

    private static int LanguageId(string? language,VocaloidSinger? singer)
    {
        int fallback=singer?.NativeLanguageId??0;
        if(string.IsNullOrWhiteSpace(language))return fallback;
        string value=language.Trim().ToLowerInvariant();
        int requested;
        if(value.Contains("english")||value=="en")requested=1;
        else if(value.Contains("chinese")||value.Contains("mandarin")||value=="zh"||value=="zh-cn")requested=4;
        else if(value.Contains("japanese")||value=="ja"||value=="jp")requested=0;
        else return fallback;
        return singer==null||singer.SupportsLanguage(requested)?requested:fallback;
    }

    private static RenderPitchResult MakePitch(RenderPhrase phrase,double anchorMs,float[] pitches,double frameMs)
    {
        if(frameMs<=0)frameMs=5;
        var ticks=new float[pitches.Length];
        for(int i=0;i<pitches.Length;i++)
            ticks[i]=phrase.timeAxis.MsPosToTickPos(anchorMs-PrerollMs+i*frameMs)-phrase.position;
        return new RenderPitchResult
        {
            ticks=ticks,
            tones=pitches,
            voiced=pitches.Select(p=>p>=0).ToArray()
        };
    }

    private static void StorePitch((USingerType SingerType,ulong Hash) key,RenderPitchResult value)
    {
        pitchCache[key]=value;
        pitchCacheOrder.Enqueue((key,value));
        while((pitchCache.Count>PitchCacheLimit||pitchCacheOrder.Count>PitchCacheLimit*2)
            &&pitchCacheOrder.TryDequeue(out var old))
        {
            if(pitchCache.TryGetValue(old.Key,out var current)&&ReferenceEquals(current,old.Value))
                pitchCache.TryRemove(old.Key,out _);
        }
    }

    public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase)
        =>pitchCache.TryGetValue((SingerType,phrase.hash),out var pitch)?pitch:null;

    public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer,URenderSettings renderSettings)
        =>Array.Empty<UExpressionDescriptor>();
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
