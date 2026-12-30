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
   separate VOCALOID6 and VOCALOID7 singer types. V6 discovery currently finds
   RynthVX package folders (`v6.yaml` + `bank.json`); V7 discovery reads
   `.vmanifest` files and creates one catalog entry per voice type. Raw V6
   model-folder discovery and a dedicated iOS voicebank import screen remain
   outstanding.
3. **Initial phrase renderers are connected:** both renderers convert OpenFlat
   phrase notes to native score JSON, request native audio and pitch buffers,
   and map the engine's 44.1 kHz output into the existing render result. Native
   G2P is used rather than forwarding OpenFlat phoneme strings, because the
   engine phoneme inventories are not yet proven interchangeable. The V7
   English G2P resource path is not configured yet, so English rendering is
   not verified.
4. Rendering limitations remain: the initial adapter uses one tempo value per
   phrase, does not yet forward expression curves, vibrato/controller data,
   phoneme timing edits, or cancellation into an active native render, and
   keeps a basic in-memory pitch cache. These need tests and refinement.
5. The VOCALOID7 spike document describes a large-stack risk, but the pinned
   `vocoder.cpp` currently stores `sides_` in a `std::vector` and resizes it
   on the heap. Keep a stress test for worker-thread stack use on an actual
   iOS device.
6. Add automated tests with synthetic fixtures and user-supplied voicebanks;
   verify score mapping, rests, phrase boundaries, tempo changes, pitch
   alignment, memory ownership, repeated render cleanup, and device playback.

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
