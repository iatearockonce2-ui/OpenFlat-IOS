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

## Required work before enabling native builds

1. Add a reproducible iOS arm64 build target for OpenV7 and link its static
   archive through the existing `NativeBuild.targets` pipeline. The C# P/Invoke
   boundary must resolve symbols from the iOS app image and match the C ABI.
2. Fix and test the OpenV7 large-stack allocation noted in
   `native/rynthvx/docs/VOCALOID7_SPIKE.md` before rendering on iOS worker
   threads.
3. Add a Rust static-library/C ABI boundary for V6, or a supported Rust
   interop strategy, and integrate it with the same iOS native build.
4. Implement OpenFlat singer discovery, voice metadata, phonemization, score
   conversion, phrase rendering, cancellation, and audio result handling
   through its existing renderer architecture.
5. Add tests with synthetic fixtures and user-supplied voicebanks; verify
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

The existing managed V7 interop scaffold is not connected to a native archive
or the OpenFlat render pipeline. Adding this submodule establishes a pinned,
reviewable source dependency only; it does not claim that either engine builds,
loads a voicebank, or renders on iOS yet.
