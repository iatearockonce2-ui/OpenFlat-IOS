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

1. **Native archive build paths are in place:** OpenV7 is compiled from C++20
   sources with Xcode's iPhoneOS SDK; the V6 bridge is compiled as a Rust
   `staticlib` for `aarch64-apple-ios`. Both archives are added to the existing
   iOS `NativeReference` pipeline. The managed P/Invoke wrappers resolve
   symbols from the app image. These build paths have not yet been run on a
   macOS/Xcode builder.
2. The V6 bridge accepts score JSON with explicit phoneme strings so OpenFlat
   can use its own phonemizers. The underlying V6 crate still contains its
   G2P dependency; licensing and the exact distribution strategy remain open.
3. The VOCALOID7 spike document describes a large-stack risk, but the pinned
   `vocoder.cpp` currently stores `sides_` in a `std::vector` and resizes it
   on the heap. The old warning appears stale; retain a runtime stress test
   to confirm worker-thread stack usage on an actual iOS device.
4. Implement OpenFlat singer discovery, voice metadata, and registration for
   V6 and V7 through its existing singer/plugin architecture.
5. Connect score conversion, phonemization, phrase rendering, cancellation,
   and returned audio/pitch data to OpenFlat's existing renderer pipeline.
6. Add tests with synthetic fixtures and user-supplied voicebanks; verify
   silence handling, phrase boundaries, pitch alignment, memory ownership,
   and repeated render cleanup.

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

Both native archives now have initial iOS build definitions, and managed C#
interop wrappers exist for V6 and V7. Neither wrapper is connected to
OpenFlat's render pipeline yet. No macOS/Xcode build, voicebank load, audio
render, or device playback has been verified.
