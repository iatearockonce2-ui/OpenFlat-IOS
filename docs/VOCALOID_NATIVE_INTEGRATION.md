# Native VOCALOID 6/7 integration

This branch integrates VOCALOID 6 and VOCALOID 7 rendering into OpenFlat's
existing editor. It does not embed or launch the RynthVX editor application.

## Pinned engine source

The engine reference is tracked as a Git submodule at `native/rynthvx`:

- Repository: https://github.com/iatearockonce2-ui/rynthvx
- Branch: `iOS-beta-0.1.5-beta-release`
- Pinned commit: `700871bcf231f752754d4fe1b08643890c6f9645`

The submodule is pinned to a commit so builds are reproducible. Update it only
after reviewing the upstream diff and third-party notices. Clone with
`git clone --recurse-submodules` or run `git submodule update --init --recursive`.

## Engine boundaries

- VOCALOID 6: Rust crate at
  `native/rynthvx/native/freeloid/engines/v6`.
- VOCALOID 7: C++20 engine at `native/rynthvx/native/openv7`, with its C ABI
  in `include/openv7/capi.h` and `src/capi.cpp`.
- Voicebanks and model files must remain user-provided. They must not be
  bundled into OpenFlat or checked into either source repository.
- OpenFlat's existing `IRenderer`, singer/plugin registry, project model,
  and iOS app remain the host integration points.

## Implementation status and remaining work

1. **Native build integration is wired:** OpenV7 is compiled from C++20
   sources with Xcode's iPhoneOS SDK; the V6 bridge is compiled as a Rust
   `staticlib` for `aarch64-apple-ios`. Both archives are added to the iOS
   `NativeReference` pipeline. The iOS workflow now checks out the engine
   submodule recursively and installs the Rust iOS target. A feature-branch
   build workflow is configured, but its first build has not yet been
   confirmed successful.
2. **Singer discovery and registration are implemented:** the core now has
   separate VOCALOID6 and VOCALOID7 singer types. V6 discovery finds RynthVX
   packages (`v6.yaml` + `bank.json`) and materializes small packages for raw
   V6 model folders. Model files are symlinked into the cache where supported,
   with a copy fallback; shared `VOCALOID6.vpit` / `.vtmg` files can be found
   in parent model folders. The original bank folder is never modified. V7
   discovery reads `.vmanifest` files and creates
   one catalog entry per voice type. The singer manager now has a folder-import
   action for adding voicebank directories to the existing singers folder.
3. **Initial phrase renderers are connected:** both renderers convert OpenFlat
   phrase notes to native score JSON, request native audio and pitch buffers,
   and map the engine's 44.1 kHz output into the existing render result.
   Overlapping notes are partitioned into monophonic native passes and mixed
   back together; project tempo maps are converted to a constant native tempo
   while preserving note timing. OpenFlat phoneme tokens are forwarded per note and converted by the
   native engine's language-specific model-phoneme converter. When a note has
   no explicit phoneme tokens, the native frontend can use its G2P path. For VOCALOID7 English G2P, place the
   user-supplied `G2PAManager_ENG.dll` in OpenFlat's `Dependencies` folder;
   this path is passed to the engine, but English rendering is not yet verified.
4. Expression forwarding is partial: OpenFlat's DYN curve is applied by the
   host audio pipeline; BRE curve data is forwarded to native `S5Air`, and
   GENC is range-converted to native `S5Character`. Pitch bends and vibrato
   represented in the phrase pitch grid are forwarded as native pitch edits.
   Other expression curves and native AI note-expression fields still need
   explicit semantic mappings. Cancellation is checked between native passes
   but cannot interrupt a render already running inside the native engine.
5. The VOCALOID7 spike document describes a large-stack risk, but the pinned
   `vocoder.cpp` currently stores `sides_` in a `std::vector` and resizes it
   on the heap. Keep a stress test for worker-thread stack use on an actual
   iOS device.
6. Add automated tests with synthetic fixtures and user-supplied voicebanks;
   verify score mapping, rests, phrase boundaries, tempo changes, pitch
   alignment, memory ownership, repeated render cleanup, and device playback.

## Adding voicebanks in the iOS app

OpenFlat provides a dedicated drop-in directory at
`Documents/VOCALOID Voicebanks` (under the app's sandboxed data directory).
The directory is created during singer discovery.

- **Automatic discovery:** place an extracted, user-owned VOCALOID6 or
  VOCALOID7 voicebank folder anywhere beneath `VOCALOID Voicebanks`.
  OpenFlat scans this directory during singer discovery and on refresh.
  Reopen Singer Management or use its refresh action after adding/removing
  folders while the app is running.
- **In-app installation:** in Singer Management choose
  **VOCALOID 6 / 7 Voicebank Folder**, then select the bank folder. OpenFlat
  moves or copies it into `VOCALOID Voicebanks`, avoiding name collisions
  with a numeric suffix.
- VOCALOID7 banks are detected from their `.vmanifest` files. Each manifest
  voice type appears as a separate singer.
- VOCALOID6 packages with `v6.yaml` and `bank.json` are detected directly.
  Raw V6 model folders are also indexed by creating small metadata packages
  in the app cache; the original `.vtb2`, `.vpit`, and `.vtmg` files stay
  in the user-provided folder.
- To use VOCALOID7 English lyrics, place the user-supplied
  `G2PAManager_ENG.dll` in the app's `Dependencies` folder. Japanese and
  Chinese use the engine's built-in frontends.

Only copy voicebanks that the user is licensed and authorized to use. OpenFlat
does not download, bundle, or redistribute voicebanks or Yamaha model assets.

## Third-party licensing gate

The RynthVX root project is MIT, but that does not automatically relicense
vendored engines or their assets.

- The V6 crate declares MIT, while its shared G2P dependency includes
  OpenSV-derived GPL-3.0-only material. The V6 port also identifies
  BudweiserLinuxPort/OpenV6 as its upstream and states that upstream has no
  standalone license file. A distributable build must resolve these notices
  and obligations, or replace/exclude the affected components.
- The OpenV7 source tree does not contain a standalone license file in the
  pinned revision. Do not redistribute or package that source until its
  applicable license/permission is established. Keep the submodule reference
  and attribution intact while this is unresolved.

## Status

The repository now contains native build definitions, C# interop wrappers,
V6/V7 singer discovery, singer type registration, and initial phrase renderer
adapters. This is implementation work, not a verified working release: no
successful macOS/Xcode build, voicebank load, audio render, or device playback
has yet been confirmed.

### Phoneme timing and expression status

The VOCALOID7 score adapter forwards OpenFlat's per-phoneme onset positions as native `phonemeTicks` offsets (relative to each note); the pinned OpenV7 parser and language converter accept and preserve these hints when model tokens are expanded. The VOCALOID6 bridge currently has a narrower `NoteInput` schema and does not consume `phonemeTicks`, so edited phoneme timing is not yet preserved by V6. The shared renderer now omits V7-only timing and vibrato fields from V6 score JSON rather than relying on the V6 parser to silently ignore them.

Pitch bends and vibrato already represented in OpenFlat's phrase pitch grid are forwarded through the native pitch contour when a phrase is monophonic. Polyphonic phrases are split into native monophonic lanes and mixed; a single pitch contour is deliberately not applied across multiple simultaneous lanes. Native AI note-expression fields are present in both engine score schemas, but OpenFlat's current phrase snapshot does not expose equivalent per-note values to this adapter. They remain unadvertised until a source value and range can be mapped. Native controller curves `S5Air` and `S5Character` are now emitted from OpenFlat BRE and GENC respectively; the GENC range is converted from -100..100 to the native -64..63 range.

### Supported OpenFlat expression data

OpenFlat DYN remains host-applied after native synthesis. OpenFlat BRE curve values (-100..100) are forwarded as native `S5Air`; GENC values (-100..100) are converted to native `S5Character` (-64..63). These are the verified curve paths currently connected, not a claim that every similarly named control is interchangeable. Native AI note-expression fields (pitch fine/drift/scaling/transition, amplitude, and vibrato depth) exist in both score schemas but are not yet wired to editable OpenFlat note data. Tension (TENC), voicing (VOIC), and the legacy per-note GEN/BRE controls are not mapped to native controls yet.
