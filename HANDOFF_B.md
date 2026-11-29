# HANDOFF_B (Part B: brain + UI)

Not compiled here (no .NET SDK in the sandbox). Brace/paren balance checked only. Please run CI and expect a few small compile fixes.

## Done
**P0**
- `Brain/SentryBrain.cs`: full state machine (Disarmed/Armed/Alert/Recording/CameraProblem), arming (manual, ArmOnLock, AutoArmWhenAway), unlock watch window, all 5 triggers, 2-hit rule (1 hit for Unknown face), marks (max 1 per 3 s, lock/unlock marks are held until allowed), PostRoll stop, LockOnIntruder escalation, camera-health problem + 5 min retry, live mode/source/fps changes.
- `Brain/SubjectMath.cs`: merges subjects within 0.25 X; if ANY member of a cluster is Owner the whole cluster is Owner (so an un-enrolled RGB view of me does not trigger when IR knows me).
- `Brain/SentryCfgUtil.cs`: JSON clone of SentryConfig + SetMode helper.
- `UI/WatchingEye.cs`: click-through multi-monitor eye, ~30 fps only while visible, per-state look, spring-damped following (no X flip), saccades, pupil by Size, 1.5 s hold then idle sweep. Windows are destroyed when Disarmed/CameraProblem.
- `Program.cs`: Cerberus wiring, mutex `Local\Cerberus.Single`, `CleanTemp()` on exit, retention on start, live Guard/Sentry/Off switching.
- `Core/GuardController.cs`: `SetExternalCameraOwner(bool)`; Gate() holds off while true. Nothing else changed.

**P1**: `TrayHost` (Arm/Disarm, Mode submenu, Incidents..., Enroll RGB camera, SentryState dot/text incl. blue = RGB not enrolled, "N incident(s) while you were away" balloon), `IncidentsWindow`, Sentry tab in `SettingsWindow` (Guard/Sentry tabs), `EnrollmentWindow(IModalEnrollment, CamKind)` overload, RGB-not-enrolled hint.

**P2**: "Test the eye" button (8 s demo) and Ctrl+Alt+S hotkey (logs a message if the key is taken).

## Needs Part A to confirm
1. `IIncidentRecorder.Attach(hub)` is called on every arm (after `StartAsync`). It must be safe to call repeatedly (no double subscription).
2. `ISentryConfigStore.Save` must update `Current` before raising `Changed` (tray does `SetMode` then `Arm()`).
3. `IncidentStore`/`IncidentRecorder`/`CameraHub`/`SubjectTracker`/`ModalEnrollment`/`JsonSentryConfigStore` must be public with the contract ctors, and `IncidentStore`/`IncidentRecorder` must expose `Recording`, `Ended` etc. via the interfaces.
4. `hub.Health(kind)` must report `Ok` while a camera is streaming; I treat Both as healthy if either camera is Ok.
5. `IIncidentStore.Changed` should fire on pin/delete/new incident (the Incidents window refreshes only from it).

## Known risks / decisions
- Motion level is ignored while the owner is in view; non-owner Motion subjects still trigger.
- A person standing within 0.25 X of the owner is merged into the owner cluster (hidden).
- Owner-return disarm needs 3 s of verified owner, no non-owner for 5 s, and (for manual arm) the owner must have been absent once. Then 3 min auto-arm cooldown. Manual Disarm blocks auto-arm until keyboard/mouse input.
- Input-while-away is ignored for 4 s after unlock and while the owner was seen in the last 10 s.
- During the unlock watch window the eye is shown over my own desktop (by design); lower `WatchAfterUnlockSec` or hide the eye if that is annoying.
- Disarm stops tracker + hub synchronously on the calling thread; `rec.Stop()` runs on the brain's background queue (exit path stops it synchronously).
- Not used: `PresenceReading.OnlookerPresent`.
- `EnrollmentWindow` still mirrors the preview; RGB preview uses the `IrFrame` Gray8 that `EnrollProgress` carries.
