# HANDOFF_PIC_B: picture authentication wiring (Part B)

## Build status
Not built as an app: no WPF / WinRT / OpenCvSharp references available here.
- .NET 8: PicService, both guard files, both sentry files, PictureWindow, SettingsWindow.Pic and TrayHost.Pic compile **against hand-written stubs**.
- All sources parse (only missing-reference errors).
- Nothing has been run. CI is the first real compile. WPF API slips would be the likely errors.

## Done
- `AuthMethod { Face, Pic, Either }` (default Face), saved in config.json. Unknown values fall back to Face.
- One `PicAuth`, created in Program.cs, wrapped by `Engine/PicService.cs` (burst capture, camera ownership, lockout).
- Settings (Guard tab): "Authentication" card with method selector, view count, Enroll picture, Test picture.
- `UI/PictureWindow.cs`: camera capture with live preview, image file, up to 3 views, LastError, Remove, live Test.
- Tray: "Enroll picture". Guard and sentry wiring.
- PicAuth, PicGeometry, DpapiPicStore and Contracts.Pic are untouched.

New: `Core/AuthMethod.cs`, `Engine/PicService.cs`, `UI/PictureWindow.cs`, and `*.Pic.cs` for GuardController, SentryBrain, SettingsWindow, TrayHost.

## Edits to existing files (not purely additive)
Wiring could not be done without these. With method = Face, behaviour should be the same as before.
- `Contracts.cs`: one new AppConfig property (the file says DO NOT CHANGE; the task asked for the property).
- `JsonConfigStore.Clamp`: validates the new value.
- `GuardController`: `partial`; Gate and CheckNowAsync skip the face requirements when a picture method is active; Gate holds while the picture window is open; RunCheckAsync calls `EvaluateAuthAsync` and drops stale results.
- `SentryBrain`: `partial`; calls `TryPictureProbe`; face owner-return is off for Pic; no auto-arm while the picture window is open.
- `SettingsWindow`: `partial`; `Clone` copies AuthMethod (otherwise any save would reset it).
- `TrayHost`: `partial`; menu item, settings card hookup, RGB enrollment holds picture checks, no "enroll your face" popup for picture users.
- `Program.cs`: creates and passes PicService.

## Decisions
- **No picture enrolled = Face**, whatever is selected. Choosing Pic can't silently turn protection off.
- **Guard, Pic:** every scheduled check needs the picture. Not shown = Miss (normal retries, then lock). Camera unavailable = Unavailable (no lock, as with IR).
- **Guard, Either:** face first; the RGB camera opens only if face fails. A failed picture leaves the face verdict unchanged.
- **Sentry:** a pass means "owner is back": disarm, 180 s auto-arm cooldown. It only probes while armed, unlocked, outside the after-unlock watch window, more than 5 s after arming, and when there is input, motion or a face. At least 6 s between probes.
- A pass disarms even if an unknown face is in view (a picture-only owner is "Unknown"). Manual arm does not require you to leave first.
- **Pic in Sentry:** a recognised face still suppresses triggers but no longer disarms. To change that, edit `FaceDisarmAllowed`.
- **Lockout:** 5 failures within 2 min pauses picture checks for 2 min. Cleared by a pass, a face match (guard Either), a Windows unlock, or enroll/remove. Locked out counts as a failed check, never as a pass. Test is exempt.
- **Camera:** guard opens a private RGB-only hub per check. Sentry reuses its hub's RGB stream, or opens a private one if the source is IR only. Picture checks never take the IR gate. The window disarms the sentry and holds checks off while open.

## Limits to know about
- **Pic-only guard is demanding.** There is no prompt or preview, only the camera LED. With default settings, expect a lock roughly 30 s after a scheduled check starts if the picture isn't shown. "Either" is the practical choice.
- Sentry probes count passing movement as failed attempts, so the picture can be locked out for 2 min when you return. Ctrl+Alt+S and the tray still work.
- A picture-only owner who returns starts a recording before the pass disarms it. With "Lock the PC if a stranger stays" on, show the picture quickly.
- Anyone holding a copy of the same image passes. Use one that isn't public.

## Check on a real camera (in this order)
1. **False accept from background.** Camera capture crops to the box, but background inside the box is learned. With the picture put away, Test must say Not matched, from your usual seat and empty room. If it matches, remove it and re-enroll (filling the box) or use an image file.
2. Also test that a different picture does not match.
3. Tune `PicAuth` thresholds with Test (printed and phone screen; glare, dim light, distance).
4. 640x480 resolution after the crop: does camera enrollment reach 100 keypoints?
5. A private RGB session gives at least 12 frames in about 2 s; 500 ms warm-up is enough for exposure.
6. Sentry with source Both and with IR only (two cameras open at once).
7. Lock/unlock and mode switching during a check; the LED goes off afterwards.
8. Preview mirroring and guide box alignment on a 16:9 camera.
