# HANDOFF_PIC_A: picture-auth engine (Part A)

New files only, nothing existing was changed:
- `src/Argus/Contracts.Pic.cs`: shared contract (`PicResult`, `IPicAuth`), verbatim, do not change.
- `src/Argus/Engine/PicAuth.cs`: engine. `new PicAuth()` (parameterless) implements `IPicAuth`.
- `src/Argus/Engine/PicGeometry.cs`: pure homography sanity check (no OpenCV).
- `src/Argus/Engine/DpapiPicStore.cs`: `%AppData%\Cerberus\pic.dat`, DPAPI (CurrentUser), own entropy string. Stores only keypoint coordinates + 128-float SIFT descriptors per view (max 3). The picture itself is never stored.

## Verified here vs not
- Verified: everything compiles against the contract; geometry, multi-frame decision and store round trip passed a small console test (mirrored / tiny / huge / extreme-perspective quads rejected; 12/20 matching frames pass, 11/20 fail; one lucky frame can't pass).
- Compiled against OpenCvSharp **main (v5)** sources, not 4.13 (the 4.13 tag isn't downloadable here). Calls used: `SIFT.Create`, `Feature2D.DetectAndCompute`, `BFMatcher.KnnMatch`, `Cv2.FindHomography` (IEnumerable<Point2d> overload, RANSAC), `Cv2.CreateCLAHE`, `Cv2.Laplacian`, `Cv2.MeanStdDev`, `Cv2.ImDecode(byte[])`, `Cv2.CountNonZero`, `Mat.ConvertTo`. If CI errors, they are the first suspects.
- NOT verified: the real SIFT + RANSAC path on actual images (no native OpenCV or camera here). Thresholds are untuned guesses.

## Pipeline
Per frame: gray -> max 800 px (never upscaled) -> sharpness gate (variance of Laplacian >= 20) -> CLAHE -> SIFT (1500 pts) -> kNN ratio test 0.75 -> RANSAC homography (4 px) -> `PicGeometry.IsPlausible` -> inlier count (best over the enrolled views).
Burst (`Evaluate`, up to 30 evenly spaced frames): drop blurry frames; need >= 6 usable; pass when >= 60% of usable frames reach 25 inliers (same as median >= 25, so one lucky/bad frame can't swing it); stops early once that is satisfied. `Score` = median inliers / 50, capped at 1 (about 0.5 = just passing). `Detail` text shows e.g. `14/20 frames matched, median 61 inliers (need 25)`, use it to tune.
I dropped the "homography must stay consistent across frames" idea: a hand-held picture moves a lot over 2 s, so it would reject real users.

## Tuning knobs (public consts on PicAuth)
`MinInliers` (25), `PassFraction` (0.6), `MinUsableFrames` (6), `MinSharpness` (20), `RatioTest`, `RansacPx`, `MaxFeatures`, `MaxDim`. PicGeometry has area / edge-ratio / aspect limits.

## For Part B
- Extra member beyond the contract: `PicAuth.LastError` (string?, reason the last Enroll* returned false, null on success). Show it in the enroll UI. It is not on `IPicAuth`.
- Use the RGB camera: pass `CamFrame.Bgr24` frames (IR can't see phone screens). Gray8-only frames work as a fallback.
- `EnrollFromFile` takes jpg/png/bmp/webp (decoded from memory, so non-ASCII paths are fine); it needs >= 100 keypoints, so flat images are refused. `EnrollFromFrame` also rejects blurry frames.
- Max 3 views; a 4th returns false until `Clear()` is called (no per-view removal in the contract).
- All methods are thread-safe-ish (lock around state); `Evaluate` never throws and takes ~1-3 s for 20-30 frames (SIFT per frame), so call it off the UI thread.
- Lockout / cooldown after failed attempts is Part B's job.
