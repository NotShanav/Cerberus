# HANDOFF_A (Part A, Engine)

**Nothing here was compiled** (no .NET SDK in the sandbox). Let CI be the compiler; expect possibly a few small API-signature fixes in OpenCvSharp calls.

## Done
- **P0**: `AppPaths` (+ one-time face.dat/config.json migration), `JsonSentryConfigStore`, `CameraHub`, `IncidentStore`, `IncidentRecorder`. `JsonConfigStore`, `ActivityLog`, `DpapiEnrollmentStore` now use `%AppData%\Cerberus`.
- **P1**: `SubjectTracker`, `ModalEnrollment`, `FaceEngine.DetectFaces` (via new `IMultiFaceEngine` in `Sentry/MultiFace.cs`; old methods untouched). `DpapiEnrollmentStore` got a `(string fileName)` ctor.
- **P2**: lock-screen probe (logs frame counts while locked, at 10 s and on unlock); Cerberus branding in csproj (AssemblyName/Product/Description), `installer/Argus.iss` (new AppId, names, exe), `release.yml` artifact names.
- Nothing skipped.

## Things Part B / wiring must know
1. **Stop the CameraHub before IR enrollment.** `IrCamera` has one gate; the hub holds the IR stream, so `ModalEnrollment.EnrollAsync(Ir)` would wait and time out. RGB enrollment opens its own private hub and is fine.
2. `CameraHub.StartAsync` ct is only used for the wait (max 8 s for first frames); it does not stop the cameras later. `Available(kind)` is only known after a start attempt.
3. Frame handlers run on camera threads: enqueue, don't process inline. Recorder and tracker already do.
4. `MotionLevel` is raw: it also rises when the owner moves. Trigger on non-owner subjects, not MotionLevel alone. Motion subjects that merely cover a detected face are suppressed.
5. Observation lists each camera's subjects separately (Part B de-duplicates). Subjects are reported for 0.6 s after last seen, ids expire after 1.5 s. Owner -> Unknown needs 3 consecutive misses; Unknown -> Owner is immediate.
6. Recorder extras (not in contract): `Detach()`. `Start()` flushes pre-roll synchronously (a few hundred ms). Thumbnail = first live frame, refreshed once on the first `Mark()`.
7. `thumb.jpg` is stored **unencrypted** (spec said one thumb.jpg). Clips + key.bin only are encrypted (AES-GCM chunked, DPAPI-wrapped key). Say so if you want the thumb encrypted too.
8. Retention: `MaxSessions` counts non-pinned sessions only; `MaxTotalMB` counts everything; pinned and live sessions are never deleted. Folders without meta.json are deleted. Crashed sessions get End set and plain clips encrypted on startup.
9. Startup-with-Windows registry value is still named "Argus" (JsonConfigStore unchanged apart from the path); installer uninstall also removes that name.

## Risks to check first on CI / device
- `new VideoWriter(path, FourCC.MJPG, fps, size, true)` overload and `Cv2.ImEncode(..., int[])`.
- RGB capture: format pick (~640 px), Bgra8 reader subtype with fallback. If RGB stays `NotFound`/`Error`, check the log and Windows camera privacy ("desktop apps").
- Lock probe tells whether frames flow while locked; no lock-screen recording is promised.
