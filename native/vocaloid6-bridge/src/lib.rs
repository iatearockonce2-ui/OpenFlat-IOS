use std::{
    ffi::{CStr, CString, c_char, c_void},
    panic::{AssertUnwindSafe, catch_unwind},
    path::Path,
    ptr,
};

use freeloid_engine_api::VoiceProviderProgress;
use freeloid_engine_v6::{scan_voice_choices, ScoreNote, V6Engine};
use serde::{Deserialize, Serialize};

pub struct Vocaloid6EngineHandle {
    engine: V6Engine,
}

#[repr(C)]
pub struct Vocaloid6Render {
    samples: *mut f32,
    sample_count: usize,
    pitches: *mut f32,
    pitch_count: usize,
    pitch_frame_ms: f64,
    notes_json: *mut c_char,
    positions_json: *mut c_char,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RenderRequest {
    tempo_bpm: f64,
    language_id: i32,
    notes: Vec<NoteInput>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NoteInput {
    start_tick: i64,
    duration_tick: i64,
    pitch: i32,
    lyric: String,
    #[serde(default)]
    phonemes: String,
    language_id: i32,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct RenderedNoteOutput {
    start_tick: i64,
    duration_tick: i64,
    pitch: i32,
    phonemes: String,
    language_id: i32,
}

fn set_error(target: *mut *mut c_char, message: impl AsRef<str>) {
    if target.is_null() {
        return;
    }
    let message = message.as_ref().replace('\0', " ");
    let value = CString::new(message).unwrap_or_else(|_| CString::new("VOCALOID6 native error").unwrap());
    unsafe { *target = value.into_raw(); }
}

unsafe fn read_c_string(value: *const c_char, label: &str) -> Result<String, String> {
    if value.is_null() {
        return Err(format!("{label} is null"));
    }
    unsafe { CStr::from_ptr(value) }
        .to_str()
        .map(str::to_owned)
        .map_err(|_| format!("{label} is not valid UTF-8"))
}

fn into_raw_slice(values: Vec<f32>) -> (*mut f32, usize) {
    let boxed = values.into_boxed_slice();
    let len = boxed.len();
    if len == 0 {
        return (ptr::null_mut(), 0);
    }
    (Box::into_raw(boxed) as *mut f32, len)
}

unsafe fn free_slice(pointer: *mut f32, len: usize) {
    if !pointer.is_null() {
        let slice = ptr::slice_from_raw_parts_mut(pointer, len);
        unsafe { drop(Box::from_raw(slice)); }
    }
}

fn empty_render() -> Vocaloid6Render {
    Vocaloid6Render {
        samples: ptr::null_mut(),
        sample_count: 0,
        pitches: ptr::null_mut(),
        pitch_count: 0,
        pitch_frame_ms: 0.0,
        notes_json: ptr::null_mut(),
        positions_json: ptr::null_mut(),
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vocaloid6_free(pointer: *mut c_void) {
    if !pointer.is_null() {
        unsafe { drop(CString::from_raw(pointer.cast())); }
    }
}


#[unsafe(no_mangle)]
pub unsafe extern "C" fn vocaloid6_scan(
    root: *const c_char,
    error: *mut *mut c_char,
) -> *mut c_char {
    if !error.is_null() {
        unsafe { *error = ptr::null_mut(); }
    }
    let scanned = catch_unwind(AssertUnwindSafe(|| -> std::result::Result<String, String> {
        let root = unsafe { read_c_string(root, "VOCALOID6 scan root")? };
        let mut progress = |_event: VoiceProviderProgress| {};
        let result = scan_voice_choices(Path::new(&root), &mut progress)?;
        let voices: Vec<serde_json::Value> = result.voices.into_iter().map(|voice| {
            serde_json::json!({
                "engineId": voice.engine_id,
                "name": voice.name,
                "rootPath": voice.root_path.to_string_lossy(),
                "voicePath": voice.voice_path.to_string_lossy(),
                "subtitle": voice.subtitle,
                "artworkPath": voice.artwork_path.map(|path| path.to_string_lossy().into_owned()),
                "defaultPhonemizer": voice.default_phonemizer
            })
        }).collect();
        serde_json::to_string(&serde_json::json!({
            "voices": voices,
            "warnings": result.warnings
        })).map_err(|e| e.to_string())
    }));
    match scanned {
        Ok(Ok(json)) => CString::new(json).map(CString::into_raw).unwrap_or(ptr::null_mut()),
        Ok(Err(message)) => {
            set_error(error, message);
            ptr::null_mut()
        }
        Err(_) => {
            set_error(error, "VOCALOID6 voicebank scan panicked");
            ptr::null_mut()
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vocaloid6_open(
    directory: *const c_char,
    speaker: i32,
    error: *mut *mut c_char,
) -> *mut Vocaloid6EngineHandle {
    if !error.is_null() {
        unsafe { *error = ptr::null_mut(); }
    }
    let opened = catch_unwind(AssertUnwindSafe(|| {
        let directory = unsafe { read_c_string(directory, "VOCALOID6 voice directory")? };
        let speaker = (speaker >= 0).then_some(speaker);
        V6Engine::load_with_speaker(Path::new(&directory), speaker)
            .map(|engine| Vocaloid6EngineHandle { engine })
            .map_err(|e| e.to_string())
    }));
    match opened {
        Ok(Ok(engine)) => Box::into_raw(Box::new(engine)),
        Ok(Err(message)) => {
            set_error(error, message);
            ptr::null_mut()
        }
        Err(_) => {
            set_error(error, "VOCALOID6 engine panicked while opening the voicebank");
            ptr::null_mut()
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vocaloid6_close(engine: *mut Vocaloid6EngineHandle) {
    if !engine.is_null() {
        unsafe { drop(Box::from_raw(engine)); }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vocaloid6_render(
    engine: *mut Vocaloid6EngineHandle,
    score_json: *const c_char,
    result: *mut Vocaloid6Render,
    error: *mut *mut c_char,
) -> i32 {
    if !error.is_null() {
        unsafe { *error = ptr::null_mut(); }
    }
    if !result.is_null() {
        unsafe { *result = empty_render(); }
    }
    if engine.is_null() || result.is_null() {
        set_error(error, "VOCALOID6 engine and render result are required");
        return 0;
    }

    let rendered = catch_unwind(AssertUnwindSafe(|| -> Result<Vocaloid6Render, String> {
        let score_text = unsafe { read_c_string(score_json, "VOCALOID6 score JSON")? };
        let request: RenderRequest = serde_json::from_str(&score_text)
            .map_err(|e| format!("VOCALOID6 score JSON: {e}"))?;
        let notes: Vec<ScoreNote> = request.notes.into_iter().map(|note| ScoreNote {
            start_tick: note.start_tick,
            duration_tick: note.duration_tick,
            pitch: note.pitch,
            lyric: note.lyric,
            phonemes: note.phonemes,
            language_id: note.language_id,
        }).collect();
        let engine = unsafe { &*engine };
        let rendered = engine.engine.render_score(request.tempo_bpm, request.language_id, &notes)
            .map_err(|e| e.to_string())?;
        let notes: Vec<RenderedNoteOutput> = rendered.notes.iter().map(|note| RenderedNoteOutput {
            start_tick: note.start_tick,
            duration_tick: note.duration_tick,
            pitch: note.pitch,
            phonemes: note.phonemes.clone(),
            language_id: note.language_id,
        }).collect();
        let notes_json = serde_json::to_string(&notes)
            .map_err(|e| format!("VOCALOID6 notes JSON: {e}"))?;
        let positions_json = serde_json::to_string(&rendered.positions)
            .map_err(|e| format!("VOCALOID6 positions JSON: {e}"))?;
        // Construct both owned C strings before transferring either allocation
        // across the FFI boundary. If the second conversion fails (for example,
        // because it contains an interior NUL), the first CString is then dropped
        // normally instead of leaking its raw allocation.
        let notes_json = CString::new(notes_json).map_err(|e| e.to_string())?;
        let positions_json = CString::new(positions_json).map_err(|e| e.to_string())?;
        let (samples, sample_count) = into_raw_slice(rendered.samples);
        let (pitches, pitch_count) = into_raw_slice(rendered.pitches);
        Ok(Vocaloid6Render {
            samples,
            sample_count,
            pitches,
            pitch_count,
            pitch_frame_ms: rendered.pitch_frame_ms,
            notes_json: notes_json.into_raw(),
            positions_json: positions_json.into_raw(),
        })
    }));

    match rendered {
        Ok(Ok(value)) => {
            unsafe { *result = value; }
            1
        }
        Ok(Err(message)) => {
            set_error(error, message);
            0
        }
        Err(_) => {
            set_error(error, "VOCALOID6 engine panicked while rendering");
            0
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn vocaloid6_render_free(result: *mut Vocaloid6Render) {
    if result.is_null() {
        return;
    }
    let result = unsafe { &mut *result };
    unsafe {
        free_slice(result.samples, result.sample_count);
        free_slice(result.pitches, result.pitch_count);
        if !result.notes_json.is_null() {
            drop(CString::from_raw(result.notes_json));
        }
        if !result.positions_json.is_null() {
            drop(CString::from_raw(result.positions_json));
        }
    }
    *result = empty_render();
}
