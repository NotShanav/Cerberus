# HANDOFF_FIX: enrollment freezing at 1/N

Compile-checked the new/changed enrollment code against the real contracts with stubs for OpenCV/WinRT/CameraHub (builds clean). IrCamera.cs, FaceEngine.cs and EnrollmentWindow.cs edits are small and were only reviewed by eye. CI is still the real compiler. Not tested on a camera.

## Most likely root cause (not confirmed on hardware)
Windows Hello IR alternates lit / emitter-off frames. `IrCamera.StreamAsync` kept only the latest frame and yielded at most every 100 ms; enrollment then tried one frame per 250 ms. That cadence can lock onto the dark frames, so after one lucky sample every attempt is "no face" and nothing tells the user. Guard checks already filtered emitter-off frames, enrollment did not.

## Changes
- `IrCamera.StreamAsync`: yields the brightest frame since the last yield (also used by CameraHub).
- `EnrollmentService` (IR) and `ModalEnrollment.EnrollRgbAsync` (RGB), rewritten loops:
  - emitter-off frames skipped without using an attempt (IR)
  - per-call engine timeout (6 s IR / 8 s RGB); 2 timeouts in a row abort with a message
  - stall watchdog: no frames for 5 s (10-12 s for the first frame) aborts cleanly with Retry
  - overall cap raised 40 s -> 90 s; progress is reported ~5x/s so the preview keeps moving
  - rejection hints after 1.5 s without progress: "Can't see your face", "Move a little closer", "Face the camera and keep still", "Hold still and look at the screen"
  - consistency gate now compares against the mean of unit-length embeddings, only from 5 samples, cosine < 0.4; 12 outliers in a row restarts capture instead of rejecting forever
  - saving is verified (`HasEnrollment`) before reporting success
  - the old `Mean()`/`Sum()` helpers were raw sums and are gone
- `FaceEngine.ExtractEmbedding` records `LastReject` (NoFace / LowQuality / Error).
- `EnrollmentWindow` shows the specific failure text (`EnrollmentDiag.LastFailure`) instead of the generic one.
- New `Engine/EnrollmentHelper.cs`: `EmitterFilter`, `EnrollmentMath`, `RejectKind`, `EnrollmentDiag`.

## If it still freezes, check %AppData%\Cerberus\activity.log
- `Enroll ended with N/20 samples (...)` ends every failed run with the reason and counters (frames, emitter-off skipped, rejected, outliers, restarts).
- `emitter-off skipped` huge and `frames` small -> camera/driver problem, not the loop.
- `rejected` huge with `Enroll: no face detected` / `face rejected (quality x)` -> detector/quality gate (FaceEngine.Process, quality >= 0.25).
- `face engine call timed out` -> native hang in YuNet/SFace.
